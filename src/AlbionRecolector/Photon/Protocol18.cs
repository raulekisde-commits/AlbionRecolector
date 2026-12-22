using System.Buffers.Binary;
using System.Text;

namespace AlbionRecolector.Photon;

/// <summary>Tipo propio de Photon que no se decodifica (se guarda el código y los bytes).</summary>
public sealed record PhotonCustomType(byte TypeCode, byte[] Data);

/// <summary>Mensaje Photon ya decodificado: request, response o evento.</summary>
public sealed record PhotonMessage(PhotonMessageKind Kind, byte Code, short ReturnCode, Dictionary<byte, object?> Parameters);

public enum PhotonMessageKind : byte
{
    Request = 2,
    Response = 3,
    Event = 4
}

/// <summary>
/// Lector del formato de serialización "Protocol 18" de Photon, el que usa Albion Online.
/// Escrito de cero a partir del formato (códigos de tipo y orden de bytes); no reutiliza código de
/// StatisticsAnalysisTool.
/// </summary>
public ref struct Protocol18Reader
{
    // códigos de tipo de Protocol 18
    private const byte TBoolean = 2, TByte = 3, TShort = 4, TFloat = 5, TDouble = 6, TString = 7, TNull = 8,
        TCompressedInt = 9, TCompressedLong = 10, TInt1 = 11, TInt1Neg = 12, TInt2 = 13, TInt2Neg = 14,
        TLong1 = 15, TLong1Neg = 16, TLong2 = 17, TLong2Neg = 18, TCustom = 19, TDictionary = 20, THashtable = 21,
        TObjectArray = 23, TOperationRequest = 24, TOperationResponse = 25, TEventData = 26,
        TBoolFalse = 27, TBoolTrue = 28, TShortZero = 29, TIntZero = 30, TLongZero = 31, TFloatZero = 32,
        TDoubleZero = 33, TByteZero = 34, TArray = 64, TBoolArray = 66, TByteArray = 67, TShortArray = 68,
        TFloatArray = 69, TDoubleArray = 70, TStringArray = 71, TCompressedIntArray = 73, TCompressedLongArray = 74,
        TCustomArray = 83, TDictionaryArray = 84, THashtableArray = 85, TCustomSlim = 128, TCustomSlimMax = 228;

    private readonly ReadOnlySpan<byte> _data;
    private int _pos;
    private int _depth;

    /// <summary>Niveles de listas dentro de listas que se aceptan: más que esto es un paquete roto o armado a propósito.</summary>
    private const int MaxDepth = 64;

    public Protocol18Reader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
        _depth = 0;
    }

    public int Position => _pos;

    public static PhotonMessage ReadMessage(PhotonMessageKind kind, ReadOnlySpan<byte> payload)
    {
        var r = new Protocol18Reader(payload);
        return kind switch
        {
            PhotonMessageKind.Request => r.ReadRequest(),
            PhotonMessageKind.Response => r.ReadResponse(),
            PhotonMessageKind.Event => r.ReadEvent(),
            _ => throw new InvalidDataException($"Tipo de mensaje Photon desconocido: {kind}")
        };
    }

    public PhotonMessage ReadRequest()
    {
        byte code = ReadByte();
        return new PhotonMessage(PhotonMessageKind.Request, code, 0, ReadParameterTable());
    }

    public PhotonMessage ReadResponse()
    {
        byte code = ReadByte();
        short returnCode = ReadShort();
        _ = ReadValue(ReadByte()); // mensaje de debug (string o null)
        return new PhotonMessage(PhotonMessageKind.Response, code, returnCode, ReadParameterTable());
    }

    public PhotonMessage ReadEvent()
    {
        byte code = ReadByte();
        return new PhotonMessage(PhotonMessageKind.Event, code, 0, ReadParameterTable());
    }

    public Dictionary<byte, object?> ReadParameterTable()
    {
        int count = ReadByte();
        var result = new Dictionary<byte, object?>(count);
        for (int i = 0; i < count; i++)
        {
            byte key = ReadByte();
            result[key] = ReadValue(ReadByte());
        }
        return result;
    }

    public object? ReadValue() => ReadValue(ReadByte());

    public object? ReadValue(byte type)
    {
        Enter();
        var value = ReadValueCore(type);
        _depth--;
        return value;
    }

    private void Enter()
    {
        if (++_depth > MaxDepth) throw new InvalidDataException("Demasiados niveles anidados en Protocol18");
    }

    private object? ReadValueCore(byte type)
    {
        if (type >= TCustomSlim && type <= TCustomSlimMax)
        {
            return ReadCustom((byte)(type - TCustomSlim));
        }

        switch (type)
        {
            case 0:
            case TNull: return null;
            case TBoolean: return ReadByte() != 0;
            case TByte: return ReadByte();
            case TShort: return ReadShort();
            case TFloat: return BinaryPrimitives.ReadSingleLittleEndian(Take(4));
            case TDouble: return BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
            case TString: return ReadString();
            case TCompressedInt: return ZigZag32(ReadVarUInt32());
            case TCompressedLong: return ZigZag64(ReadVarUInt64());
            case TInt1: return (int)ReadByte();
            case TInt1Neg: return -(int)ReadByte();
            case TInt2: return (int)ReadUShort();
            case TInt2Neg: return -(int)ReadUShort();
            case TLong1: return (long)ReadByte();
            case TLong1Neg: return -(long)ReadByte();
            case TLong2: return (long)ReadUShort();
            case TLong2Neg: return -(long)ReadUShort();
            case TCustom: return ReadCustom(ReadByte());
            case TDictionary: return ReadDictionary();
            case THashtable: return ReadHashtable();
            case TObjectArray: return ReadObjectArray();
            case TOperationRequest: return ReadRequest();
            case TOperationResponse: return ReadResponse();
            case TEventData: return ReadEvent();
            case TBoolFalse: return false;
            case TBoolTrue: return true;
            case TShortZero: return (short)0;
            case TIntZero: return 0;
            case TLongZero: return 0L;
            case TFloatZero: return 0f;
            case TDoubleZero: return 0d;
            case TByteZero: return (byte)0;
            case TArray: return ReadObjectArray(); // arreglo de arreglos: cada elemento trae su tipo
            case TBoolArray: return ReadBoolArray();
            case TByteArray: return Take(ReadLength()).ToArray();
            case TShortArray: { int n = ReadLength(); var a = new short[n]; for (int i = 0; i < n; i++) a[i] = ReadShort(); return a; }
            case TFloatArray: { int n = ReadLength(); var a = new float[n]; for (int i = 0; i < n; i++) a[i] = BinaryPrimitives.ReadSingleLittleEndian(Take(4)); return a; }
            case TDoubleArray: { int n = ReadLength(); var a = new double[n]; for (int i = 0; i < n; i++) a[i] = BinaryPrimitives.ReadDoubleLittleEndian(Take(8)); return a; }
            case TStringArray: { int n = ReadLength(); var a = new string[n]; for (int i = 0; i < n; i++) a[i] = ReadString(); return a; }
            case TCompressedIntArray: { int n = ReadLength(); var a = new int[n]; for (int i = 0; i < n; i++) a[i] = ZigZag32(ReadVarUInt32()); return a; }
            case TCompressedLongArray: { int n = ReadLength(); var a = new long[n]; for (int i = 0; i < n; i++) a[i] = ZigZag64(ReadVarUInt64()); return a; }
            case TCustomArray:
                {
                    int n = ReadLength();
                    byte code = ReadByte();
                    var a = new PhotonCustomType[n];
                    for (int i = 0; i < n; i++) a[i] = new PhotonCustomType(code, Take(ReadLength()).ToArray());
                    return a;
                }
            case TDictionaryArray:
                {
                    var (k, v) = ReadDictionaryHeader();
                    int n = ReadLength();
                    var a = new Dictionary<object, object?>[n];
                    for (int i = 0; i < n; i++) a[i] = ReadDictionaryBody(k, v);
                    return a;
                }
            case THashtableArray:
                {
                    int n = ReadLength();
                    var a = new Dictionary<object, object?>[n];
                    for (int i = 0; i < n; i++) a[i] = ReadHashtable();
                    return a;
                }
            default:
                throw new InvalidDataException($"Tipo Protocol18 no soportado: {type}");
        }
    }

    private PhotonCustomType ReadCustom(byte code) => new(code, Take(ReadLength()).ToArray());

    private object?[] ReadObjectArray()
    {
        int n = ReadLength();
        var a = new object?[n];
        for (int i = 0; i < n; i++) a[i] = ReadValue(ReadByte());
        return a;
    }

    private bool[] ReadBoolArray()
    {
        int n = ReadLength();
        var a = new bool[n];
        for (int i = 0; i < n; i += 8)
        {
            byte bits = ReadByte();
            for (int b = 0; b < 8 && i + b < n; b++) a[i + b] = (bits & (1 << b)) != 0;
        }
        return a;
    }

    private Dictionary<object, object?> ReadHashtable()
    {
        int n = ReadLength();
        var d = new Dictionary<object, object?>(n);
        for (int i = 0; i < n; i++)
        {
            object? key = ReadValue(ReadByte());
            object? value = ReadValue(ReadByte());
            if (key != null) d[key] = value;
        }
        return d;
    }

    private Dictionary<object, object?> ReadDictionary()
    {
        var (k, v) = ReadDictionaryHeader();
        return ReadDictionaryBody(k, v);
    }

    // Cabecera de un diccionario tipado: tipo de clave y tipo de valor (0 = cada elemento trae su tipo).
    // Si el valor es un diccionario o un arreglo, la cabecera trae además los tipos anidados.
    private (byte key, byte value) ReadDictionaryHeader()
    {
        byte k = ReadByte();
        byte v = ReadByte();
        if (v == TDictionary)
        {
            Enter();
            ReadDictionaryHeader();
            _depth--;
        }
        else if (v == TArray)
        {
            byte inner;
            do { inner = ReadByte(); } while (inner == TArray);
            v = 0;
        }
        return (k, v);
    }

    private Dictionary<object, object?> ReadDictionaryBody(byte keyType, byte valueType)
    {
        int n = ReadLength();
        var d = new Dictionary<object, object?>(n);
        for (int i = 0; i < n; i++)
        {
            object? key = keyType == 0 ? ReadValue(ReadByte()) : ReadValue(keyType);
            object? value = valueType == 0 ? ReadValue(ReadByte()) : ReadValue(valueType);
            if (key != null) d[key] = value;
        }
        return d;
    }

    private string ReadString()
    {
        int n = ReadLength();
        return n == 0 ? string.Empty : Encoding.UTF8.GetString(Take(n));
    }

    private int ReadLength()
    {
        uint n = ReadVarUInt32();
        if (n > int.MaxValue || n > (uint)(_data.Length - _pos) * 8u + 8u)
        {
            // un largo imposible = paquete roto; mejor cortar que reservar memoria de más
            throw new InvalidDataException($"Largo inválido en Protocol18: {n}");
        }
        return (int)n;
    }

    private byte ReadByte()
    {
        if (_pos >= _data.Length) throw new InvalidDataException("Fin de datos en Protocol18");
        return _data[_pos++];
    }

    private short ReadShort() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    private ushort ReadUShort() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _pos > _data.Length - n) throw new InvalidDataException("Fin de datos en Protocol18");
        var s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }

    private uint ReadVarUInt32()
    {
        uint value = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            byte b = ReadByte();
            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
        }
        return value;
    }

    private ulong ReadVarUInt64()
    {
        ulong value = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            byte b = ReadByte();
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
        }
        return value;
    }

    private static int ZigZag32(uint v) => (int)(v >> 1) ^ -(int)(v & 1);

    private static long ZigZag64(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);
}
