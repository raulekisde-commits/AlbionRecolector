using System.Buffers.Binary;

namespace AlbionRecolector.Photon;

/// <summary>
/// Arma mensajes Photon a partir del contenido UDP: cabecera del paquete, comandos (confiables,
/// no confiables y fragmentos) y reensamblado de fragmentos. Solo lee: nunca responde ni reenvía.
/// </summary>
public sealed class PhotonPacketParser
{
    private const int PacketHeaderLength = 12;   // peerId(2) flags(1) comandos(1) hora(4) challenge(4)
    private const int CommandHeaderLength = 12;  // tipo(1) canal(1) flags(1) reservado(1) largo(4) secuencia(4)
    private const byte FlagEncrypted = 0x01;
    private const byte FlagCrc = 0xCC;

    private const byte CmdSendReliable = 6;
    private const byte CmdSendUnreliable = 7;
    private const byte CmdSendFragment = 8;

    private const int MaxFragmentTotal = 4 * 1024 * 1024;
    private const int MaxFragmentBytes = 65_535;             // un fragmento entra en un datagrama UDP
    private const long MaxPendingBytes = 32L * 1024 * 1024;  // memoria de todos los mensajes a medio armar
    private const int MaxPendingAssemblies = 256;
    private static readonly TimeSpan FragmentTimeout = TimeSpan.FromSeconds(15);

    private readonly Action<PhotonMessage> _onMessage;
    private readonly Dictionary<(short peer, int challenge, byte channel, int seq), FragmentAssembly> _fragments = new();
    private long _pendingBytes;

    // últimos mensajes leídos: una retransmisión (o el mismo paquete visto por otro adaptador) trae la misma secuencia y el
    // mismo contenido. Se compara también el contenido porque cada sentido de la conexión numera por su lado.
    private const int MaxRecent = 16_384;
    private readonly HashSet<(short peer, int challenge, byte channel, int seq, int extra, int hash)> _recent = new();
    private readonly Queue<(short peer, int challenge, byte channel, int seq, int extra, int hash)> _recentOrder = new();

    public PhotonPacketParser(Action<PhotonMessage> onMessage)
    {
        _onMessage = onMessage;
    }

    /// <summary>Errores de decodificación contados (para el modo detallado).</summary>
    public int Errors { get; private set; }

    /// <summary>Mensajes repetidos que se descartaron.</summary>
    public int Repeated { get; private set; }

    private bool IsRepeated(short peer, int challenge, byte channel, int seq, int extra, ReadOnlySpan<byte> content)
    {
        var h = new HashCode();
        h.AddBytes(content);
        var key = (peer, challenge, channel, seq, extra, h.ToHashCode());
        if (!_recent.Add(key)) { Repeated++; return true; }
        _recentOrder.Enqueue(key);
        if (_recentOrder.Count > MaxRecent) _recent.Remove(_recentOrder.Dequeue());
        return false;
    }

    public void ReceiveUdpPayload(ReadOnlySpan<byte> payload)
    {
        // un datagrama puede traer más de un paquete Photon seguido
        while (payload.Length >= PacketHeaderLength)
        {
            int used = ReceivePacket(payload);
            if (used <= 0) return;
            payload = payload[used..];
        }
    }

    // devuelve cuántos bytes ocupó el paquete (0 si está roto)
    private int ReceivePacket(ReadOnlySpan<byte> p)
    {
        short peerId = BinaryPrimitives.ReadInt16BigEndian(p);
        byte flags = p[2];
        int commandCount = p[3];
        int challenge = BinaryPrimitives.ReadInt32BigEndian(p[8..]);

        if (flags == FlagEncrypted)
        {
            return 0; // cifrado: no se puede leer (y no hace falta: lo que se usa viaja sin cifrar)
        }

        int offset = PacketHeaderLength + (flags == FlagCrc ? 4 : 0);

        for (int i = 0; i < commandCount; i++)
        {
            if (offset > p.Length - CommandHeaderLength) return 0;
            byte type = p[offset];
            byte channel = p[offset + 1];
            int length = BinaryPrimitives.ReadInt32BigEndian(p[(offset + 4)..]);
            if (length < CommandHeaderLength || length > p.Length - offset) return 0;

            int seq = BinaryPrimitives.ReadInt32BigEndian(p[(offset + 8)..]);
            var body = p.Slice(offset + CommandHeaderLength, length - CommandHeaderLength);
            try
            {
                switch (type)
                {
                    case CmdSendReliable:
                        if (!IsRepeated(peerId, challenge, channel, seq, 0, body)) HandleMessage(body);
                        break;
                    case CmdSendUnreliable:
                        if (body.Length > 4 && !IsRepeated(peerId, challenge, channel, seq, 1 + BinaryPrimitives.ReadInt32BigEndian(body), body)) HandleMessage(body[4..]); // 4 bytes de secuencia no confiable
                        break;
                    case CmdSendFragment:
                        HandleFragment(body, peerId, challenge, channel);
                        break;
                }
            }
            catch (InvalidDataException)
            {
                Errors++;
            }

            offset += length;
        }

        return offset;
    }

    private void HandleMessage(ReadOnlySpan<byte> body)
    {
        // body[0] = marca de Photon (0xF3), body[1] = tipo de mensaje
        if (body.Length < 2) return;
        byte kind = body[1];
        if (kind is not ((byte)PhotonMessageKind.Request or (byte)PhotonMessageKind.Response or (byte)PhotonMessageKind.Event))
        {
            return; // otros tipos (internos de Photon o cifrados) no interesan
        }

        var message = Protocol18Reader.ReadMessage((PhotonMessageKind)kind, body[2..]);
        _onMessage(message);
    }

    private void HandleFragment(ReadOnlySpan<byte> body, short peerId, int challenge, byte channel)
    {
        if (body.Length <= 20) return;
        int startSeq = BinaryPrimitives.ReadInt32BigEndian(body);
        int count = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
        int number = BinaryPrimitives.ReadInt32BigEndian(body[8..]);
        int total = BinaryPrimitives.ReadInt32BigEndian(body[12..]);
        int fragOffset = BinaryPrimitives.ReadInt32BigEndian(body[16..]);
        var data = body[20..];

        if (total <= 0 || total > MaxFragmentTotal || count <= 0 || count > 16 * 1024 || number < 0 || number >= count
            || total > (long)count * MaxFragmentBytes || fragOffset < 0 || fragOffset > total - data.Length)
        {
            Errors++;
            return;
        }

        CleanupFragments();

        var key = (peerId, challenge, channel, startSeq);
        if (!_fragments.TryGetValue(key, out var asm) || asm.Total != total || asm.Count != count)
        {
            if (asm != null) Forget(key);
            if (_fragments.Count >= MaxPendingAssemblies || _pendingBytes + total > MaxPendingBytes)
            {
                _fragments.Clear();
                _pendingBytes = 0;
            }
            asm = new FragmentAssembly(total, count);
            _fragments[key] = asm;
            _pendingBytes += total;
        }

        if (!asm.Add(number, fragOffset, data))
        {
            return;
        }

        if (asm.IsComplete)
        {
            Forget(key);
            if (!IsRepeated(peerId, challenge, channel, startSeq, 0, asm.Buffer)) HandleMessage(asm.Buffer);
        }
    }

    private void Forget((short, int, byte, int) key)
    {
        if (_fragments.Remove(key, out var asm)) _pendingBytes -= asm.Total;
    }

    private void CleanupFragments()
    {
        if (_fragments.Count == 0) return;
        var now = DateTime.UtcNow;
        List<(short, int, byte, int)>? old = null;
        foreach (var (k, v) in _fragments)
        {
            if (now - v.LastSeen > FragmentTimeout) (old ??= new()).Add(k);
        }
        if (old != null) foreach (var k in old) Forget(k);
    }

    private sealed class FragmentAssembly
    {
        private readonly bool[] _got;
        private int _gotCount;
        private int _gotBytes;

        public FragmentAssembly(int total, int count)
        {
            Total = total;
            Count = count;
            Buffer = new byte[total];
            _got = new bool[count];
            LastSeen = DateTime.UtcNow;
        }

        public int Total { get; }
        public int Count { get; }
        public byte[] Buffer { get; }
        public DateTime LastSeen { get; private set; }
        public bool IsComplete => _gotCount == Count && _gotBytes == Total;

        public bool Add(int number, int offset, ReadOnlySpan<byte> data)
        {
            LastSeen = DateTime.UtcNow;
            if (_got[number]) return false; // repetido (retransmisión)
            data.CopyTo(Buffer.AsSpan(offset));
            _got[number] = true;
            _gotCount++;
            _gotBytes += data.Length;
            return true;
        }
    }
}
