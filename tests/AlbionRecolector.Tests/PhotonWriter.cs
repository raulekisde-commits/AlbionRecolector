using System.Buffers.Binary;
using System.Text;

namespace AlbionRecolector.Tests;

/// <summary>Arma paquetes Photon / Protocol18 de prueba (solo para los tests).</summary>
internal static class PhotonWriter
{
    public static byte[] Event(byte photonCode, Dictionary<byte, object?> parameters) =>
        Message(4, w => { w.Add(photonCode); WriteTable(w, parameters); });

    public static byte[] Request(byte photonCode, Dictionary<byte, object?> parameters) =>
        Message(2, w => { w.Add(photonCode); WriteTable(w, parameters); });

    public static byte[] Response(byte photonCode, Dictionary<byte, object?> parameters) =>
        Message(3, w => { w.Add(photonCode); w.AddRange(new byte[] { 0, 0 }); w.Add(8); WriteTable(w, parameters); });

    // contenido de un comando confiable: 0xF3, tipo de mensaje, datos
    private static byte[] Message(byte kind, Action<List<byte>> body)
    {
        var w = new List<byte> { 0xF3, kind };
        body(w);
        return w.ToArray();
    }

    public static void WriteTable(List<byte> w, Dictionary<byte, object?> p)
    {
        w.Add((byte)p.Count);
        foreach (var (k, v) in p)
        {
            w.Add(k);
            WriteValue(w, v);
        }
    }

    public static void WriteValue(List<byte> w, object? v)
    {
        switch (v)
        {
            case null: w.Add(8); break;
            case bool b: w.Add(b ? (byte)28 : (byte)27); break;
            case byte b: w.Add(3); w.Add(b); break;
            case short s: w.Add(4); w.AddRange(Le16(s)); break;
            case int i: w.Add(9); VarUInt(w, (uint)((i << 1) ^ (i >> 31))); break;
            case long l: w.Add(10); VarUInt64(w, (ulong)((l << 1) ^ (l >> 63))); break;
            case string s: w.Add(7); WriteString(w, s); break;
            case byte[] a: w.Add(67); VarUInt(w, (uint)a.Length); w.AddRange(a); break;
            case short[] a: w.Add(68); VarUInt(w, (uint)a.Length); foreach (var x in a) w.AddRange(Le16(x)); break;
            case int[] a: w.Add(73); VarUInt(w, (uint)a.Length); foreach (var x in a) VarUInt(w, (uint)((x << 1) ^ (x >> 31))); break;
            case long[] a: w.Add(74); VarUInt(w, (uint)a.Length); foreach (var x in a) VarUInt64(w, (ulong)((x << 1) ^ (x >> 63))); break;
            case string[] a: w.Add(71); VarUInt(w, (uint)a.Length); foreach (var x in a) WriteString(w, x); break;
            case object[] a: w.Add(23); VarUInt(w, (uint)a.Length); foreach (var x in a) WriteValue(w, x); break;
            default: throw new NotSupportedException(v.GetType().Name);
        }
    }

    private static byte[] Le16(short s) { var b = new byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, s); return b; }

    private static void WriteString(List<byte> w, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        VarUInt(w, (uint)b.Length);
        w.AddRange(b);
    }

    private static void VarUInt(List<byte> w, uint v)
    {
        while (v >= 0x80) { w.Add((byte)(v | 0x80)); v >>= 7; }
        w.Add((byte)v);
    }

    private static void VarUInt64(List<byte> w, ulong v)
    {
        while (v >= 0x80) { w.Add((byte)(v | 0x80)); v >>= 7; }
        w.Add((byte)v);
    }

    /// <summary>Paquete Photon con comandos confiables (uno por mensaje).</summary>
    public static byte[] Packet(params byte[][] messages)
    {
        var w = new List<byte>();
        w.AddRange(new byte[] { 0, 1 });          // peerId
        w.Add(0);                                  // flags
        w.Add((byte)messages.Length);
        w.AddRange(Be32(0));                       // hora
        w.AddRange(Be32(1234));                    // challenge
        int seq = 1;
        foreach (var m in messages)
        {
            w.Add(6); w.Add(0); w.Add(0); w.Add(0); // confiable, canal 0
            w.AddRange(Be32(12 + m.Length));
            w.AddRange(Be32(seq++));
            w.AddRange(m);
        }
        return w.ToArray();
    }

    /// <summary>El mismo mensaje partido en fragmentos, cada uno en su propio paquete.</summary>
    public static List<byte[]> Fragmented(byte[] message, int fragmentSize, int startSeq = 77)
    {
        var packets = new List<byte[]>();
        int count = (message.Length + fragmentSize - 1) / fragmentSize;
        for (int n = 0; n < count; n++)
        {
            int off = n * fragmentSize;
            var data = message.AsSpan(off, Math.Min(fragmentSize, message.Length - off)).ToArray();
            var w = new List<byte>();
            w.AddRange(new byte[] { 0, 1, 0, 1 });
            w.AddRange(Be32(0));
            w.AddRange(Be32(1234));
            w.Add(8); w.Add(0); w.Add(0); w.Add(0);
            w.AddRange(Be32(12 + 20 + data.Length));
            w.AddRange(Be32(startSeq + n));
            w.AddRange(Be32(startSeq));
            w.AddRange(Be32(count));
            w.AddRange(Be32(n));
            w.AddRange(Be32(message.Length));
            w.AddRange(Be32(off));
            w.AddRange(data);
            packets.Add(w.ToArray());
        }
        return packets;
    }

    private static byte[] Be32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); return b; }
}
