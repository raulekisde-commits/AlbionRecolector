using AlbionRecolector.Albion;
using AlbionRecolector.Capture;
using AlbionRecolector.Cloud;
using AlbionRecolector.Export;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;

namespace AlbionRecolector;

public static class Program
{
    private const string Help = """
        AlbionRecolector: lee de forma pasiva el tráfico de Albion Online y guarda para la web Smogg
        la party, los estimados de los ítems y las pestañas del banco / cofre de la guild.
        Además guarda, solo en la carpeta (no se manda a internet), el log de energía sifonada
        de la guild en EnergiaSifonada.txt: se llena al abrir en el juego el log de la cuenta de la guild.

        Uso:
          AlbionRecolector                    escucha todos los adaptadores de red
          AlbionRecolector --adaptadores      lista los adaptadores
          AlbionRecolector --adaptador N      escucha solo el adaptador N
          AlbionRecolector --pcap archivo     lee una captura grabada (para probar sin jugar)
          AlbionRecolector --carpeta DIR      guarda todo en DIR, como antes (por ejemplo %USERPROFILE%\Smogg-SA para subirlo a mano
                                              en la web). Sin esto guarda en una carpeta temporal (%TEMP%\AlbionRecolector)
                                              solo lo que la web todavía no recibió: lo ya enviado se borra del disco.
          AlbionRecolector --detalle          muestra más mensajes (cada guardado, cada envío, errores repetidos)
          AlbionRecolector --puertos 5055,5056  usa estos puertos UDP en vez de los de protocol-map.json
          AlbionRecolector --volcar-guild     guarda en VolcadoGuild.txt (en la carpeta) los mensajes que pueden traer la lista
                                              de la guild (tecla G) y las conexiones / desconexiones, para descubrir su formato.
                                              Queda solo en tu PC; mandá ese archivo para que se programe el lector.
          AlbionRecolector --diagnostico      si usás ExitLag u otra VPN y no llega nada: muestra por qué
                                              adaptador y puertos UDP pasa el tráfico (solo cuenta, no guarda)

        Con ExitLag u otra VPN de juegos: dejá el programa en el adaptador por defecto (escucha todos,
        incluidos los virtuales). Si a los 20 segundos de entrar al juego no llega nada, el programa avisa.

        Envío directo a la web Smogg por internet (además de guardar en la carpeta):
          AlbionRecolector --nube ENLACE      guarda otro enlace (SMGR1.…, lo da la web en Pestañas y recolector → Recolector en la nube),
                                              por ejemplo el de clave personal para mandar también las pestañas del banco.
                                              Sin esto ya manda la party y los estimados al enlace público que trae de fábrica.
          AlbionRecolector --login            abre la web, entrás con Discord, tocás «Vincular recolector» y listo: guarda tu clave
                                              solo (con la clave personal si tu cuenta es de staff; si no, el enlace público).
                                              No hace falta copiar nada a mano. Usá --web URL si la web está en otra dirección.
          AlbionRecolector --sin-publico      no manda party ni estimados (con clave personal sigue mandando las pestañas)
          AlbionRecolector --probar-nube      manda una prueba a la web y dice si funciona (o por qué no)
          AlbionRecolector --sin-nube         esta vez no manda nada a internet
          AlbionRecolector --nube-quitar      borra el enlace guardado (vuelve al público de fábrica)

        Necesita Npcap (https://npcap.com) instalado. Ctrl+C para salir.
        """;

    public static async Task<int> Main(string[] args)
    {
        var opts = Options.Parse(args);
        if (opts.ShowHelp) { Console.WriteLine(Help); return 0; }
        void Log(string m) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
        void Detail(string m) { if (opts.Verbose) Log(m); }

        if (opts.ListDevices)
        {
            var devices = PcapCapture.Devices();
            for (int i = 0; i < devices.Count; i++) Console.WriteLine($"{i}: {PcapCapture.Describe(devices[i])}");
            return 0;
        }

        if (opts.Login)
        {
            if (!LoginFlow.IsValidWebUrl(opts.WebUrl ?? LoginFlow.DefaultWebUrl, out var web)) { Log("La dirección de la web tiene que ser https://…"); return 1; }
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            var linked = await LoginFlow.RunAsync(web, Log, LoginFlow.OpenBrowser, TimeSpan.FromMinutes(5), cancel.Token);
            if (linked == null) return 1;
            linked.Save(CloudConfig.DefaultPath);
            Log(linked.HasKey
                ? "Vinculado con tu cuenta: además de party y estimados, se mandan las pestañas del banco. Guardado en " + CloudConfig.DefaultPath
                : "Vinculado: tu cuenta no está autorizada para las pestañas, así que se manda party y estimados. Guardado en " + CloudConfig.DefaultPath);
            Log("Ya podés abrir AlbionRecolector normalmente.");
            return 0;
        }

        // protocol-map.json al lado del programa (o con --protocol-map) tiene prioridad; si no, el que viene adentro del .exe
        var mapPath = opts.ProtocolMap ?? ProtocolMap.Find();
        var map = mapPath != null ? ProtocolMap.Load(mapPath) : ProtocolMap.LoadEmbedded();
        Detail($"Códigos de {mapPath ?? "protocol-map.json incluido en el programa"} (StatisticsAnalysis {map.SyncedWithSa?[..7] ?? "?"}).");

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

        var useTemp = opts.Folder == null;
        var folder = new SmoggFolder(opts.Folder ?? SmoggFolder.TempFolder);
        var legacy = new SmoggFolder(SmoggFolder.LegacyFolder);
        if (useTemp && !folder.HasData && legacy.HasData)
        {
            // primera vez con la carpeta temporal: se trae lo de Smogg-SA para no perder nada (se manda lo que falte)
            legacy.LoadInto(items, vaults, Log);
            legacy.LoadSiphoned(dispatcher.Siphoned, Log);
            vaults.Changed = items.EstimatesChanged = dispatcher.Siphoned.Changed = true;
            Log($"Ahora se guarda en una carpeta temporal ({folder.Folder}). Lo de {legacy.Folder} ya se pasó: esa carpeta no se usa más y la podés borrar.");
        }
        else
        {
            folder.LoadInto(items, vaults, Detail);
            folder.LoadSiphoned(dispatcher.Siphoned, Detail);
        }

        if (opts.CloudRemove)
        {
            if (File.Exists(CloudConfig.DefaultPath)) File.Delete(CloudConfig.DefaultPath);
            Log("Se borró el enlace de la nube.");
            return 0;
        }
        CloudConfig? cloudCfg = null;
        if (opts.CloudLink != null)
        {
            cloudCfg = CloudConfig.FromLink(opts.CloudLink, out var err);
            if (cloudCfg == null) { Log(err); return 1; }
            cloudCfg.Save(CloudConfig.DefaultPath);
            Log("Enlace guardado en " + CloudConfig.DefaultPath);
        }
        else if (!opts.NoCloud)
        {
            // prioridad: --nube (acá arriba) > enlace guardado antes con --nube > enlace público de fábrica
            cloudCfg = CloudConfig.Load(CloudConfig.DefaultPath) ?? CloudConfig.FromLink(CloudConfig.DefaultPublicLink, out _);
        }
        CloudExporter? cloud = null;
        CtaSync? cta = null;
        if (cloudCfg == null && !opts.NoCloud)
        {
            Log("SIN ENLACE DE LA WEB: no se manda nada a internet (solo se guarda en la carpeta). Copiá el enlace público de la web (Pestañas y recolector → Recolector en la nube) y abrí el programa una vez con:  AlbionRecolector.exe --nube \"SMGR1.…\"");
        }
        if (cloudCfg != null)
        {
            var install = InstallId.LoadOrCreate(InstallId.DefaultPath);
            var sender = new CloudSender(cloudCfg, install);
            if (opts.ProbeCloud)
            {
                var r = await sender.PushAsync("est", new System.Text.Json.Nodes.JsonObject { ["items"] = new System.Text.Json.Nodes.JsonObject() }, CancellationToken.None);
                Log(r == PushResult.Ok
                    ? "Prueba OK: la web recibió el envío. Si la party no aparece, entrá a una party en el juego con el programa abierto."
                    : $"Prueba FALLÓ ({r}): {sender.LastError}");
                return r == PushResult.Ok ? 0 : 1;
            }
            if (!opts.NoPublic && opts.PcapFile == null) cta = new CtaSync(dispatcher, new CtaApi(cloudCfg, install, sender), Log);
            var ctaNow = cta;
            // la party solo se manda con un CTA en curso en la web (inscripción cerrada y sin terminar)
            cloud = new CloudExporter(dispatcher, sender, Log, detail: Detail)
            {
                SendPublic = !opts.NoPublic,
                PartyWhen = ctaNow == null ? () => false : () => ctaNow.Running
            };
            var host = new Uri(cloudCfg.Url).Host;
            var pub = opts.NoPublic ? "no se manda party ni estimados (--sin-publico)" : "se mandan los estimados de ítems y, solo durante un CTA en curso, la party (los ve la guild; no llevan tu cuenta)";
            var vaultsMsg = cloudCfg.HasKey ? "con tu clave personal también las pestañas del banco / cofre" : "sin clave personal no se mandan las pestañas del banco / cofre";
            Log($"Web Smogg ({host}): {pub}; {vaultsMsg}. Solo se manda lo que la web no tiene.");
            if (cta != null) Log("Con un CTA en curso en la web (inscripción cerrada y sin terminar) se manda la party, el loot y quién de la guild está conectado. Fuera del CTA no se manda la party.");
        }

        // en la carpeta temporal se borran las pestañas que la web ya tiene (si se mandan); con --carpeta se guarda todo
        var prune = useTemp && cloud != null && cloudCfg!.HasKey && !opts.NoCloud;
        var exporter = new SmoggExporter(dispatcher, folder, Log) { SkipSentTab = prune ? CloudExporter.AlreadySent : null };


        GuildDump? guildDump = null;
        StreamWriter? dumpFile = null;
        if (opts.DumpGuild)
        {
            var dumpDir = opts.Folder ?? SmoggFolder.LegacyFolder;   // a mano del usuario, no en la carpeta temporal
            Directory.CreateDirectory(dumpDir);
            var dumpPath = Path.Combine(dumpDir, "VolcadoGuild.txt");
            dumpFile = new StreamWriter(dumpPath, append: true, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            var dumpLock = new object();
            guildDump = new GuildDump(map, line => { lock (dumpLock) { dumpFile.WriteLine(line); } });
            Log($"Volcado de guild activo: {dumpPath}. Tocá G en el juego, abrí la lista de miembros y esperá que alguien se conecte o desconecte.");
        }
        using var dumpFileDispose = dumpFile;

        var parser = new PhotonPacketParser(m =>
        {
            dispatcher.OnMessage(m);
            guildDump?.OnMessage(m);
        });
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
            ReportWritten(exporter.Flush(), party, dispatcher.Siphoned, Log, Detail);
            if (cloud != null) await FlushCloud(cloud, Log, Detail, TimeSpan.FromMinutes(2));
            Log($"Loot leído: {loot.Count} líneas.");
            if (guildDump != null) Log($"Volcado de guild: {guildDump.Count} mensajes.");
            Log($"Listo. Errores de lectura: {parser.Errors}.");
            return 0;
        }

        var opened = capture.StartLive(opts.Device, Detail);
        if (opened == 0)
        {
            Log("No se pudo abrir ningún adaptador. ¿Está instalado Npcap? (https://npcap.com). Con --detalle se ve el motivo de cada uno.");
            return 1;
        }
        Detail($"Guardando en {folder.Folder}. Filtro: {capture.Filter}.");
        Log($"Escuchando {opened} adaptador{(opened == 1 ? "" : "es")} de red. Abrí el juego; Ctrl+C para salir.");
        if (opts.Diagnostic) Log("Modo diagnóstico: cada 10 s se muestran los puertos UDP más activos por adaptador.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            var started = DateTime.UtcNow;
            var lastDiag = started;
            bool warned = false, reportedFirst = false;
            int lastDumpCount = 0, lastGuildList = 0;
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
                ReportWritten(exporter.Flush(), party, dispatcher.Siphoned, Log, Detail);
                lock (dispatcher.Sync)
                {
                    if (dispatcher.Guild.ListVersion != lastGuildList)
                    {
                        lastGuildList = dispatcher.Guild.ListVersion;
                        Log($"Lista de {dispatcher.Guild.Guild}: {dispatcher.Guild.MemberCount} miembros, {dispatcher.Guild.OnlineCount} conectados.");
                    }
                }
                if (guildDump != null && guildDump.Count != lastDumpCount)
                {
                    lastDumpCount = guildDump.Count;
                    Log($"Volcado de guild: {guildDump.Count} mensajes guardados ({guildDump.KnownNames} nombres reconocidos).");
                }
                if (cloud != null) await FlushCloud(cloud, Log, Detail, TimeSpan.FromSeconds(60), stop.Token);
                if (cta != null) await cta.TickAsync(stop.Token);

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
        catch (OperationCanceledException) { }

        if (cloud != null) await FlushCloud(cloud, Log, Detail, TimeSpan.FromSeconds(10));
        ReportWritten(exporter.Flush(), party, dispatcher.Siphoned, Log, Detail);
        return 0;
    }

    private static async Task FlushCloud(CloudExporter cloud, Action<string> log, Action<string> detail, TimeSpan limit, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await cloud.FlushAsync(cts.Token);
            var s = cloud.LastSummary;
            // pestañas y party se avisan siempre; los estimados solos (pasan todo el tiempo), solo con --detalle
            if (s.Party || s.Tabs > 0) log($"Web ✓ {s}.");
            else if (s.Any) detail($"Web ✓ {s}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { log("El envío a la web tardó demasiado; se reintenta."); }
    }

    private static void ReportWritten(IReadOnlyList<string> files, PartyTracker party, SiphonedTracker siphoned, Action<string> log, Action<string> detail)
    {
        if (files.Contains(SmoggFolder.PartyFile))
        {
            log($"Party ({party.MemberNames.Count}): {string.Join(", ", party.MemberNames)}");
        }
        if (files.Contains(SmoggFolder.SiphonedFile)) log($"Energía sifonada: {siphoned.Entries.Count} movimientos en total.");
        if (files.Count > 0) detail($"Guardado: {string.Join(", ", files)}");
    }

    private sealed class Options
    {
        public bool ShowHelp { get; private set; }
        public bool ListDevices { get; private set; }
        public bool Verbose { get; private set; }
        public bool Diagnostic { get; private set; }
        public bool DumpGuild { get; private set; }
        public IReadOnlyList<int>? Ports { get; private set; }
        public int? Device { get; private set; }
        public string? PcapFile { get; private set; }
        public string? Folder { get; private set; }
        public string? ProtocolMap { get; private set; }
        public string? CloudLink { get; private set; }
        public bool NoCloud { get; private set; }
        public bool NoPublic { get; private set; }
        public bool ProbeCloud { get; private set; }
        public bool CloudRemove { get; private set; }
        public bool Login { get; private set; }
        public string? WebUrl { get; private set; }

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
                    case "--volcar-guild": o.DumpGuild = true; break;
                    case "--puertos": o.Ports = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToList(); break;
                    case "--nube": o.CloudLink = Next(); break;
                    case "--sin-nube": o.NoCloud = true; break;
                    case "--sin-publico": o.NoPublic = true; break;
                    case "--probar-nube": o.ProbeCloud = true; break;
                    case "--login": o.Login = true; break;
                    case "--web": o.WebUrl = Next(); break;
                    case "--nube-quitar": o.CloudRemove = true; break;
                    default: o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}
