using SharpPcap;
using SharpPcap.LibPcap;

namespace AlbionRecolector.Capture;

/// <summary>
/// Captura pasiva con Npcap (Windows) / libpcap: solo escucha los puertos UDP de Albion.
/// Nunca envía, modifica ni bloquea paquetes.
/// </summary>
public sealed class PcapCapture : IDisposable
{
    private readonly IReadOnlyList<int> _ports;
    private readonly Action<ReadOnlyMemory<byte>> _onUdpPayload;
    private readonly List<ICaptureDevice> _open = new();

    public PcapCapture(IReadOnlyList<int> ports, Action<ReadOnlyMemory<byte>> onUdpPayload)
    {
        _ports = ports;
        _onUdpPayload = onUdpPayload;
    }

    public string Filter => $"udp and ({string.Join(" or ", _ports.Select(p => $"port {p}"))})";

    public static IReadOnlyList<LibPcapLiveDevice> Devices() => LibPcapLiveDeviceList.Instance.ToList();

    public static string Describe(LibPcapLiveDevice d) =>
        $"{d.Interface?.FriendlyName ?? d.Description ?? d.Name}"
        + (d.Addresses.Count > 0 ? " [" + string.Join(", ", d.Addresses.Where(a => a.Addr?.ipAddress != null).Select(a => a.Addr.ipAddress)) + "]" : string.Empty);

    /// <summary>Abre los adaptadores elegidos (o todos los que tienen IP y no son loopback).</summary>
    public int StartLive(int? deviceIndex, Action<string> log)
    {
        var devices = Devices();
        IEnumerable<LibPcapLiveDevice> chosen = deviceIndex is int i
            ? devices.Skip(i).Take(1)
            : devices.Where(d => !d.Loopback && d.Addresses.Any(a => a.Addr?.ipAddress != null));

        foreach (var device in chosen)
        {
            try
            {
                device.Open(new DeviceConfiguration { Mode = DeviceModes.None, ReadTimeout = 500 });
                device.Filter = Filter;
                device.OnPacketArrival += OnPacket;
                device.StartCapture();
                _open.Add(device);
                log($"Escuchando: {Describe(device)}");
            }
            catch (Exception e) when (e is PcapException or DeviceNotReadyException or InvalidOperationException)
            {
                log($"No se pudo abrir {Describe(device)}: {e.Message}");
            }
        }
        return _open.Count;
    }

    /// <summary>Lee un archivo .pcap grabado (para probar sin el juego). Bloquea hasta terminar.</summary>
    public void ReadFile(string path)
    {
        using var device = new CaptureFileReaderDevice(path);
        device.Open();
        device.Filter = Filter;
        device.OnPacketArrival += OnPacket;
        device.Capture();
    }

    private void OnPacket(object sender, PacketCapture e)
    {
        var raw = e.GetPacket();
        if (UdpExtractor.TryGetUdp((int)raw.LinkLayerType, raw.Data, out var udp)
            && (_ports.Contains(udp.SourcePort) || _ports.Contains(udp.DestinationPort)))
        {
            _onUdpPayload(udp.Payload.ToArray());
        }
    }

    public void Dispose()
    {
        foreach (var d in _open)
        {
            try { d.StopCapture(); d.Close(); } catch (PcapException) { }
        }
        _open.Clear();
    }
}
