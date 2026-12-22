using System.Collections.Concurrent;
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
    private readonly Dictionary<string, LibPcapLiveDevice> _open = new();
    private readonly ConcurrentQueue<string> _stopped = new();
    private readonly HashSet<string> _failed = new();
    private string? _onlyDevice;
    private readonly bool _diagnostic;
    private readonly ConcurrentDictionary<string, int> _albionPackets = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _udpFlows = new();
    private readonly object _dedupeLock = new();
    private (int Hash, string Device, long Ticks) _last;

    /// <param name="diagnostic">Si es true escucha todo el UDP (sin filtro de puertos) solo para contar
    /// por qué puertos pasa el tráfico; a la lectura de Albion solo llegan los paquetes de los puertos conocidos.</param>
    public PcapCapture(IReadOnlyList<int> ports, Action<ReadOnlyMemory<byte>> onUdpPayload, bool diagnostic = false)
    {
        _ports = ports;
        _onUdpPayload = onUdpPayload;
        _diagnostic = diagnostic;
    }

    public string Filter => _diagnostic
        ? "udp"
        : $"udp and ({string.Join(" or ", _ports.Select(p => $"port {p}"))})";

    /// <summary>Paquetes de Albion recibidos por adaptador (nombre -> cantidad).</summary>
    public IReadOnlyDictionary<string, int> AlbionPacketsByDevice => _albionPackets;
    public int TotalAlbionPackets => _albionPackets.Values.Sum();

    /// <summary>Los 5 flujos UDP más activos de cada adaptador (solo con diagnostic).</summary>
    public IEnumerable<string> TopUdpFlows() =>
        _udpFlows.SelectMany(d => d.Value
            .OrderByDescending(f => f.Value).Take(5)
            .Select(f => $"{d.Key}: puerto {f.Key} = {f.Value} paquetes"));

    public static IReadOnlyList<LibPcapLiveDevice> Devices() => LibPcapLiveDeviceList.Instance.ToList();

    public static string Describe(LibPcapLiveDevice d) =>
        $"{d.Interface?.FriendlyName ?? d.Description ?? d.Name}"
        + (d.Addresses.Count > 0 ? " [" + string.Join(", ", d.Addresses.Where(a => a.Addr?.ipAddress != null).Select(a => a.Addr.ipAddress)) + "]" : string.Empty);

    /// <summary>Abre los adaptadores elegidos (o todos los que tienen IP y no son loopback).</summary>
    public int StartLive(int? deviceIndex, Action<string> log)
    {
        var devices = Devices();
        if (deviceIndex is int i)
        {
            _onlyDevice = devices.Skip(i).FirstOrDefault()?.Name;
            if (_onlyDevice == null) return 0;
        }
        OpenMissing(devices, log);
        return _open.Count;
    }

    /// <summary>
    /// Se llama cada tanto: cierra los adaptadores que dejaron de capturar (se cortó la red, la PC se suspendió) y abre los que
    /// falten, incluidos los que aparecieron después (una VPN abierta más tarde). Con <paramref name="all"/> reabre todos.
    /// Devuelve cuántos abrió.
    /// </summary>
    public int Recover(bool all, Action<string> log, Action<string> detail)
    {
        while (_stopped.TryDequeue(out var name))
        {
            if (!_open.Remove(name, out var lost)) continue;
            log($"Se cortó la captura en {Describe(lost)}: se vuelve a abrir solo cuando esté disponible.");
            CloseDevice(lost);
        }
        if (all)
        {
            foreach (var d in _open.Values) CloseDevice(d);
            _open.Clear();
        }
        return OpenMissing(LibPcapLiveDeviceList.New().ToList(), detail);
    }

    private void OnStopped(object sender, CaptureStoppedEventStatus status)
    {
        // corre en el hilo de captura: acá solo se anota
        if (status == CaptureStoppedEventStatus.ErrorWhileCapturing && sender is ICaptureDevice d) _stopped.Enqueue(d.Name);
    }

    private void CloseDevice(LibPcapLiveDevice d)
    {
        d.OnPacketArrival -= OnPacket;
        d.OnCaptureStopped -= OnStopped;
        try { d.StopCapture(); d.Close(); } catch (PcapException) { }
    }

    private int OpenMissing(IReadOnlyList<LibPcapLiveDevice> devices, Action<string> log)
    {
        // Todos los adaptadores que no son loopback, tengan IP o no: los túneles de gaming
        // (ExitLag, WireGuard, TAP/Wintun) crean adaptadores virtuales y no siempre muestran IP.
        var chosen = devices.Where(d => !_open.ContainsKey(d.Name) && (_onlyDevice != null ? d.Name == _onlyDevice : !d.Loopback));
        int opened = 0;
        foreach (var device in chosen)
        {
            try
            {
                device.Open(new DeviceConfiguration { Mode = DeviceModes.None, ReadTimeout = 500 });
                device.Filter = Filter;
                device.OnPacketArrival += OnPacket;
                device.OnCaptureStopped += OnStopped;
                device.StartCapture();
                _open[device.Name] = device;
                _failed.Remove(device.Name);
                opened++;
                log($"Escuchando: {Describe(device)}{(device.Interface?.FriendlyName == null ? string.Empty : $" (id {device.Name})")}");
            }
            catch (Exception e) when (e is PcapException or DeviceNotReadyException or InvalidOperationException)
            {
                if (_failed.Add(device.Name)) log($"No se pudo abrir {Describe(device)}: {e.Message}");
                CloseDevice(device);
            }
        }
        return opened;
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
        if (!UdpExtractor.TryGetUdp((int)raw.LinkLayerType, raw.Data, out var udp)) return;
        string device = (sender as ICaptureDevice)?.Name ?? "?";

        if (_diagnostic)
        {
            var flows = _udpFlows.GetOrAdd(device, _ => new ConcurrentDictionary<string, int>());
            int port = _ports.Contains(udp.SourcePort) ? udp.SourcePort
                : _ports.Contains(udp.DestinationPort) ? udp.DestinationPort
                : Math.Min(udp.SourcePort, udp.DestinationPort);
            flows.AddOrUpdate(port.ToString(), 1, (_, n) => n + 1);
        }

        if (!_ports.Contains(udp.SourcePort) && !_ports.Contains(udp.DestinationPort)) return;

        var payload = udp.Payload.ToArray();
        if (IsDuplicateFromOtherAdapter(device, payload)) return;
        _albionPackets.AddOrUpdate(device, 1, (_, n) => n + 1);
        _onUdpPayload(payload);
    }

    /// <summary>
    /// Con una VPN el mismo paquete puede verse en el adaptador virtual y en el físico. Si llega idéntico
    /// por otro adaptador en menos de 50 ms se descarta para no procesarlo dos veces.
    /// </summary>
    private bool IsDuplicateFromOtherAdapter(string device, byte[] payload)
    {
        var hash = new HashCode();
        hash.AddBytes(payload);
        int h = hash.ToHashCode();
        long now = Environment.TickCount64;
        lock (_dedupeLock)
        {
            bool dup = _last.Hash == h && _last.Device != device && now - _last.Ticks < 50;
            _last = (h, device, now);
            return dup;
        }
    }

    public void Dispose()
    {
        foreach (var d in _open.Values) CloseDevice(d);
        _open.Clear();
    }
}
