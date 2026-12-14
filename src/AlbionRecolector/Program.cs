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
          AlbionRecolector --supabase-url URL --supabase-clave CLAVE
                                              datos de la web Smogg para mandar el loot y la party del CTA
                                              (clave pública; se guardan y no hace falta repetirlos)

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
        var loot = new LootTracker(game, map.ServerRegion);
        var dispatcher = new AlbionDispatcher(map, items, vaults, party, loot: loot);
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

        CtaSync? cta = null;
        if (opts.PcapFile == null)
        {
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlbionRecolector");
            var cfg = CloudConfig.Load(Path.Combine(appData, "smogg.json"), opts.SupabaseUrl, opts.SupabaseKey);
            if (cfg.IsComplete)
            {
                var id = InstallIdentity.LoadOrCreate(Path.Combine(appData, "install.json"));
                cta = new CtaSync(dispatcher, new SupabaseSmoggApi(cfg, id), Log);
                Log("Loot y party del CTA: se mandan a la web Smogg.");
            }
            else
            {
                Log("Loot y party del CTA: sin enviar (falta --supabase-url y --supabase-clave).");
            }
        }

        var parser = new PhotonPacketParser(dispatcher.OnMessage);
        var parserLock = new object();
        void OnUdp(ReadOnlyMemory<byte> payload)
        {
            lock (parserLock) parser.ReceiveUdpPayload(payload.Span);
        }

        using var capture = new PcapCapture(map.UdpPorts, OnUdp);

        if (opts.PcapFile != null)
        {
            capture.ReadFile(opts.PcapFile);
            ReportWritten(exporter.Flush(), party, Log);
            Log($"Loot leído: {loot.Count} líneas.");
            Log($"Listo. Errores de lectura: {parser.Errors}.");
            return 0;
        }

        if (capture.StartLive(opts.Device, Log) == 0)
        {
            Log("No se pudo abrir ningún adaptador. ¿Está instalado Npcap? (https://npcap.com)");
            return 1;
        }
        Log($"Guardando en {folder.Folder}. Abrí el juego; Ctrl+C para salir.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
                ReportWritten(exporter.Flush(), party, Log);
                if (cta != null) await cta.TickAsync(stop.Token);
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
        public int? Device { get; private set; }
        public string? PcapFile { get; private set; }
        public string? Folder { get; private set; }
        public string? ProtocolMap { get; private set; }
        public string? SupabaseUrl { get; private set; }
        public string? SupabaseKey { get; private set; }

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
                    case "--supabase-url": o.SupabaseUrl = Next(); break;
                    case "--supabase-clave": o.SupabaseKey = Next(); break;
                    case "--detalle": o.Verbose = true; break;
                    default: o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}
