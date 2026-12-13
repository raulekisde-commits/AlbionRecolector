using AlbionRecolector.Albion;
using AlbionRecolector.Capture;
using AlbionRecolector.Export;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;

namespace AlbionRecolector;

public static class Program
{
    private const string Help = """
        AlbionRecolector: lee de forma pasiva el tráfico de Albion Online y guarda para la web Smogg
        la party, los estimados de los ítems y las pestañas del banco / cofre de la guild.

        Uso:
          AlbionRecolector                    escucha todos los adaptadores de red
          AlbionRecolector --adaptadores      lista los adaptadores
          AlbionRecolector --adaptador N      escucha solo el adaptador N
          AlbionRecolector --pcap archivo     lee una captura grabada (para probar sin jugar)
          AlbionRecolector --carpeta DIR      guarda en DIR (por defecto %USERPROFILE%\Smogg-SA)
          AlbionRecolector --detalle          muestra más mensajes
          AlbionRecolector --puertos 5055,5056  usa estos puertos UDP en vez de los de protocol-map.json
          AlbionRecolector --diagnostico      si usás ExitLag u otra VPN y no llega nada: muestra por qué
                                              adaptador y puertos UDP pasa el tráfico (solo cuenta, no guarda)

        Con ExitLag u otra VPN de juegos: dejá el programa en el adaptador por defecto (escucha todos,
        incluidos los virtuales). Si a los 20 segundos de entrar al juego no llega nada, el programa avisa.

        Necesita Npcap (https://npcap.com) instalado. Ctrl+C para salir.
        """;

    public static async Task<int> Main(string[] args)
    {
        var opts = Options.Parse(args);
        if (opts.ShowHelp) { Console.WriteLine(Help); return 0; }
        void Log(string m) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");

        if (opts.ListDevices)
        {
            var devices = PcapCapture.Devices();
            for (int i = 0; i < devices.Count; i++) Console.WriteLine($"{i}: {PcapCapture.Describe(devices[i])}");
            return 0;
        }

        var mapPath = opts.ProtocolMap ?? ProtocolMap.Find();
        if (mapPath == null) { Log("No se encontró protocol-map.json."); return 1; }
        var map = ProtocolMap.Load(mapPath);
        Log($"Códigos de {mapPath} (StatisticsAnalysis {map.SyncedWithSa?[..7] ?? "?"}).");

        var game = await GameData.LoadAsync(Log);
        var items = new ItemTracker(game);
        var vaults = new VaultTracker(game, items);
        var party = new PartyTracker(game);
        var dispatcher = new AlbionDispatcher(map, items, vaults, party);
        if (opts.Verbose) dispatcher.Trace += Log;

        vaults.TabCaptured += (vault, tab) =>
        {
            int count = tab.Items.Count(i => i.Quantity > 0);
            var value = tab.EstimatedSilver is long s ? $", valor estimado {s:N0} de plata" : string.Empty;
            Log($"Pestaña \"{tab.Name}\" ({vault.Location}): {count} casilleros con ítems{value}.");
        };

        var folder = new SmoggFolder(opts.Folder ?? SmoggFolder.DefaultFolder);
        folder.LoadInto(items, vaults, Log);
        var exporter = new SmoggExporter(dispatcher, folder, Log);

        var parser = new PhotonPacketParser(dispatcher.OnMessage);
        var parserLock = new object();
        void OnUdp(ReadOnlyMemory<byte> payload)
        {
            lock (parserLock) parser.ReceiveUdpPayload(payload.Span);
        }

        var ports = opts.Ports ?? map.UdpPorts;
        using var capture = new PcapCapture(ports, OnUdp, opts.Diagnostic);

        if (opts.PcapFile != null)
        {
            capture.ReadFile(opts.PcapFile);
            ReportWritten(exporter.Flush(), party, Log);
            Log($"Listo. Errores de lectura: {parser.Errors}.");
            return 0;
        }

        if (capture.StartLive(opts.Device, Log) == 0)
        {
            Log("No se pudo abrir ningún adaptador. ¿Está instalado Npcap? (https://npcap.com)");
            return 1;
        }
        Log($"Guardando en {folder.Folder}. Filtro: {capture.Filter}. Abrí el juego; Ctrl+C para salir.");
        if (opts.Diagnostic) Log("Modo diagnóstico: cada 10 s se muestran los puertos UDP más activos por adaptador.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            var started = DateTime.UtcNow;
            var lastDiag = started;
            bool warned = false, reportedFirst = false;
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
                ReportWritten(exporter.Flush(), party, Log);

                int total = capture.TotalAlbionPackets;
                if (total > 0 && !reportedFirst)
                {
                    reportedFirst = true;
                    Log("Llegó tráfico de Albion por: " + string.Join("; ",
                        capture.AlbionPacketsByDevice.Select(d => $"{d.Key} ({d.Value} paquetes)")));
                }
                if (total == 0 && !warned && DateTime.UtcNow - started > TimeSpan.FromSeconds(20))
                {
                    warned = true;
                    Log("Aún no llegó ningún paquete de Albion. Si estás en el juego y usás ExitLag u otra VPN, "
                        + "probá: 1) abrir ExitLag y el juego antes de este programa, 2) cerrar y volver a abrir "
                        + "este programa, 3) correrlo con --diagnostico y mandar lo que muestre.");
                }
                if (opts.Diagnostic && DateTime.UtcNow - lastDiag > TimeSpan.FromSeconds(10))
                {
                    lastDiag = DateTime.UtcNow;
                    foreach (var line in capture.TopUdpFlows()) Log("[diagnóstico] " + line);
                }
            }
        }
        catch (TaskCanceledException) { }

        ReportWritten(exporter.Flush(), party, Log);
        return 0;
    }

    private static void ReportWritten(IReadOnlyList<string> files, PartyTracker party, Action<string> log)
    {
        if (files.Contains(SmoggFolder.PartyFile))
        {
            log($"Party ({party.MemberNames.Count}): {string.Join(", ", party.MemberNames)}");
        }
        if (files.Count > 0) log($"Guardado: {string.Join(", ", files)}");
    }

    private sealed class Options
    {
        public bool ShowHelp { get; private set; }
        public bool ListDevices { get; private set; }
        public bool Verbose { get; private set; }
        public bool Diagnostic { get; private set; }
        public IReadOnlyList<int>? Ports { get; private set; }
        public int? Device { get; private set; }
        public string? PcapFile { get; private set; }
        public string? Folder { get; private set; }
        public string? ProtocolMap { get; private set; }

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Falta el valor de {args[i]}");
                switch (args[i])
                {
                    case "-h": case "--help": case "--ayuda": o.ShowHelp = true; break;
                    case "--adaptadores": o.ListDevices = true; break;
                    case "--adaptador": o.Device = int.Parse(Next()); break;
                    case "--pcap": o.PcapFile = Next(); break;
                    case "--carpeta": o.Folder = Next(); break;
                    case "--protocol-map": o.ProtocolMap = Next(); break;
                    case "--detalle": o.Verbose = true; break;
                    case "--diagnostico": o.Diagnostic = true; break;
                    case "--puertos": o.Ports = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList(); break;
                    default: o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}
