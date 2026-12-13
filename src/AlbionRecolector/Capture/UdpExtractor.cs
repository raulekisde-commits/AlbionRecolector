using System.Buffers.Binary;

namespace AlbionRecolector.Capture;

/// <summary>Saca el contenido UDP de un frame capturado (Ethernet, loopback de Npcap, IP crudo o Linux SLL).</summary>
public static class UdpExtractor
{
    // tipos de enlace de libpcap (DLT_*)
    public const int LinkNull = 0, LinkEthernet = 1, LinkRaw = 101, LinkRawAlt = 12, LinkLoop = 108, LinkLinuxSll = 113, LinkLinuxSll2 = 276;

    public readonly ref struct UdpDatagram
    {
        public UdpDatagram(int sourcePort, int destinationPort, ReadOnlySpan<byte> payload)
        {
            SourcePort = sourcePort;
            DestinationPort = destinationPort;
            Payload = payload;
        }

        public int SourcePort { get; }
        public int DestinationPort { get; }
        public ReadOnlySpan<byte> Payload { get; }
    }

    public static bool TryGetUdp(int linkType, ReadOnlySpan<byte> frame, out UdpDatagram udp)
    {
        udp = default;
        ReadOnlySpan<byte> ip;
        switch (linkType)
        {
            case LinkEthernet:
                {
                    if (frame.Length < 14) return false;
                    int offset = 12;
                    int etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[offset..]);
                    while (etherType is 0x8100 or 0x88A8) // VLAN
                    {
                        offset += 4;
                        if (frame.Length < offset + 2) return false;
                        etherType = BinaryPrimitives.ReadUInt16BigEndian(frame[offset..]);
                    }
                    if (etherType is not (0x0800 or 0x86DD)) return false;
                    ip = frame[(offset + 2)..];
                    break;
                }
            case LinkNull:
            case LinkLoop:
                if (frame.Length < 4) return false;
                ip = frame[4..];
                break;
            case LinkRaw:
            case LinkRawAlt:
                ip = frame;
                break;
            case LinkLinuxSll:
                if (frame.Length < 16) return false;
                ip = frame[16..];
                break;
            case LinkLinuxSll2:
                if (frame.Length < 20) return false;
                ip = frame[20..];
                break;
            default:
                return false;
        }
        return TryGetUdpFromIp(ip, out udp);
    }

    public static bool TryGetUdpFromIp(ReadOnlySpan<byte> ip, out UdpDatagram udp)
    {
        udp = default;
        if (ip.Length < 1) return false;
        int version = ip[0] >> 4;
        ReadOnlySpan<byte> l4;

        if (version == 4)
        {
            if (ip.Length < 20) return false;
            int ihl = (ip[0] & 0x0F) * 4;
            if (ihl < 20 || ip.Length < ihl) return false;
            if (ip[9] != 17) return false; // no es UDP
            ushort flagsFrag = BinaryPrimitives.ReadUInt16BigEndian(ip[6..]);
            if ((flagsFrag & 0x3FFF) != 0) return false; // fragmento IP: Albion casi no los usa; se ignoran
            int total = BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
            if (total < ihl || total > ip.Length) total = ip.Length; // largo 0 con TSO: usar lo capturado
            l4 = ip[ihl..total];
        }
        else if (version == 6)
        {
            if (ip.Length < 40 || ip[6] != 17) return false; // solo UDP sin cabeceras de extensión
            l4 = ip[40..];
        }
        else
        {
            return false;
        }

        if (l4.Length < 8) return false;
        int len = BinaryPrimitives.ReadUInt16BigEndian(l4[4..]);
        if (len < 8 || len > l4.Length) len = l4.Length;
        udp = new UdpDatagram(
            BinaryPrimitives.ReadUInt16BigEndian(l4),
            BinaryPrimitives.ReadUInt16BigEndian(l4[2..]),
            l4[8..len]);
        return true;
    }
}
