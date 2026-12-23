using System.Runtime.InteropServices;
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
        Recolector de Smogg (AlbionRecolector): lee de forma pasiva el tráfico de Albion Online y guarda para la web Smogg
        la party, los estimados de los ítems y las pestañas del banco / cofre de la guild.
        Además lee el log de energía sifonada de la guild (al abrir en el juego el log de la cuenta de la guild) y lo
        guarda en EnergiaSifonada.txt; con clave personal de staff también lo manda a la web (embotelladas).

        Lo normal es abrirlo con doble clic: no hace falta ningún otro archivo ni el cmd.
        La primera vez se abre solo la web para vincularlo con tu Discord. Con el programa abierto:
          L         vincular (o volver a vincular) con Discord
          U         actualizar a la última versión (al abrir avisa si hay una)
          A         mostrar las teclas
          Ctrl+C    salir (manda y guarda lo último)

        Opciones para usarlo desde el cmd:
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
          AlbionRecolector --actualizar       lo mismo que la tecla U: baja el último Release de GitHub, reemplaza este mismo .exe
                                              (misma carpeta y nombre, sin copias) y lo vuelve a abrir.
          AlbionRecolector --login            lo mismo que la tecla L: abre la web, entrás con Discord, tocás «Vincular recolector» y
                                              listo: guarda tu clave solo (con la clave personal si tu cuenta es de staff; si no, el
                                              enlace público). Usá --web URL si la web está en otra dirección.
          AlbionRecolector --sin-publico      no manda party ni estimados (con clave personal sigue mandando las pestañas)
          AlbionRecolector --probar-nube      manda una prueba a la web y dice si funciona (o por qué no)
          AlbionRecolector --sin-nube         esta vez no manda nada a internet
          AlbionRecolector --nube-quitar      borra el enlace guardado (vuelve al público de fábrica)

        Necesita Npcap (https://npcap.com) instalado.
        """;

    public static async Task<int> Main(string[] args)
    {
        ConsoleUi.Setup();
        int code;
        try { code = await RunAsync(args); }
        catch (Exception e) when (e is DllNotFoundException || e.InnerException is DllNotFoundException)
        {
            // sin Npcap no está wpcap.dll: es lo único que el .exe no puede traer adentro
            ConsoleUi.Log("Error", "Falta Npcap. Instalalo desde https://npcap.com (dejá marcada la opción «WinPcap API-compatible Mode») y volvé a abrir el programa.", ConsoleUi.Kind.Error);
            code = 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ConsoleUi.Log("Error", $"El programa se cerró por un error inesperado: {e.Message}", ConsoleUi.Kind.Error);
            code = 1;
        }
        // abierto con doble clic: si terminó con un error, que se pueda leer antes de que se cierre la ventana
        if (code != 0) ConsoleUi.PauseIfOwnWindow();
        return code;
    }

    private static async Task<int> RunAsync(string[] args)
    {
        Options opts;
        try { opts = Options.Parse(args); }
        catch (Exception e) when (e is ArgumentException or FormatException) { Console.WriteLine(e.Message); Console.WriteLine(Help); return 1; }
        if (opts.ShowHelp) { Console.WriteLine(Help); return 0; }

        // cada mensaje con hora, etiqueta y color; los de las otras clases llegan como Action<string>
        Action<string> Tagged(string tag) => m => ConsoleUi.Log(tag, m, ConsoleUi.Guess(m));
        var Log = Tagged("");
        var gameLog = Tagged("Juego");
        var webLog = Tagged("Web");
        var loginLog = Tagged("Login");
        void Detail(string m) { if (opts.Verbose) ConsoleUi.Log("", m); }
        void CtaLog(string m)
        {
            if (m == CtaSync.CtaStartedMessage || m == CtaSync.CtaEndedMessage) ConsoleUi.Highlight("CTA", m, ConsoleUi.Kind.Cta);
            else ConsoleUi.Log("CTA", m, ConsoleUi.Guess(m) is ConsoleUi.Kind.Info ? ConsoleUi.Kind.Cta : ConsoleUi.Guess(m));
        }

        if (opts.ListDevices)
        {
            var devices = PcapCapture.Devices();
            for (int i = 0; i < devices.Count; i++) Console.WriteLine($"{i}: {PcapCapture.Describe(devices[i])}");
            return 0;
        }

        if (!LoginFlow.IsValidWebUrl(opts.WebUrl ?? LoginFlow.DefaultWebUrl, out var web)) { Log("La dirección de la web tiene que ser https://…"); return 1; }

        // vincular con Discord: abre la web, la persona entra con Discord y toca «Vincular recolector»; el enlace queda guardado
        async Task<CloudConfig?> LinkWithDiscord(CancellationToken ct)
        {
            var linked = await LoginFlow.RunAsync(web, loginLog, LoginFlow.OpenBrowser, TimeSpan.FromMinutes(5), ct);
            if (linked == null) return null;
            linked.Save(CloudConfig.DefaultPath);
            loginLog(linked.HasKey
                ? "Vinculado con tu Discord: además de party y estimados, se mandan las pestañas del banco."
                : "Vinculado con tu Discord: tu cuenta no está autorizada para las pestañas, así que se manda party y estimados.");
            return linked;
        }

        ConsoleUi.Banner(Version);

        var updateLog = Tagged("Versión");
        var exePath = Updater.ExePath;
        if (exePath != null) Updater.CleanUp(exePath);   // el .exe viejo de la última actualización

        if (opts.Update)
        {
            if (exePath == null) { updateLog("Solo se puede actualizar el AlbionRecolector.exe publicado."); return 1; }
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            var latest = await Updater.LatestAsync(updateLog, cancel.Token);
            if (latest == null) { updateLog("No se pudo saber cuál es la última versión."); return 1; }
            if (latest.Version <= Updater.Current) { updateLog($"Ya tenés la última versión (v{Version})."); return 0; }
            updateLog($"Bajando {latest.Tag} ({latest.Size / 1_048_576.0:N1} MB)…");
            var file = await Updater.DownloadAsync(latest, exePath, updateLog, cancel.Token);
            if (file == null) return 1;
            if (!Updater.Swap(exePath, file, out var swapErr)) { updateLog($"No se pudo reemplazar el .exe ({swapErr}): no se cambió nada."); return 1; }
            updateLog($"Actualizado a {latest.Tag}. Se abre la versión nueva.");
            Updater.Relaunch(exePath, args);
            return 0;
        }

        if (opts.Login)
        {
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            if (await LinkWithDiscord(cancel.Token) == null) return 1;
            Log("Ya podés abrir el Recolector de Smogg normalmente.");
            return 0;
        }

        // siempre el protocol-map.json que viene adentro del .exe, salvo que se pida otro con --protocol-map: uno viejo que haya
        // quedado al lado (las primeras versiones lo traían suelto) haría leer con códigos de otro parche
        var mapPath = opts.ProtocolMap;
        if (mapPath == null && File.Exists(Path.Combine(AppContext.BaseDirectory, "protocol-map.json")))
            Detail("Hay un protocol-map.json al lado del programa: no se usa (para usarlo: --protocol-map archivo).");
        var map = mapPath != null ? ProtocolMap.Load(mapPath) : ProtocolMap.LoadEmbedded();
        Detail($"Códigos de {mapPath ?? "protocol-map.json incluido en el programa"} (StatisticsAnalysis {map.SyncedWithSa?[..7] ?? "?"}).");

        var game = await GameData.LoadAsync(gameLog);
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
            gameLog($"Pestaña \"{tab.Name}\" ({vault.Location}): {count} casilleros con ítems{value}.");
        };

        vaults.TabIncomplete += (vault, tab, missing) =>
            gameLog($"Ojo: la pestaña \"{tab.Name}\" ({vault.Location}) se leyó a medias (faltan {missing} casilleros) y no se guarda ni se manda. Cerrala y volvé a abrirla.");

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
            // prioridad: --nube (acá arriba) > enlace guardado antes (--nube o vinculado con Discord) > enlace público de fábrica
            cloudCfg = CloudConfig.Load(CloudConfig.DefaultPath) ?? CloudConfig.FromLink(CloudConfig.DefaultPublicLink, out _);
        }
        if (cloudCfg == null && !opts.NoCloud)
        {
            Log("SIN ENLACE DE LA WEB: no se manda nada a internet (solo se guarda en la carpeta). Tocá L en esta ventana para vincular con Discord.");
        }

        var exporter = new SmoggExporter(dispatcher, folder, gameLog);
        // copia en disco del loot hasta que la web lo tenga (no con una captura grabada ni si no se manda loot)
        var lootFile = opts.PcapFile == null && !opts.NoCloud && !opts.NoPublic && !opts.ProbeCloud ? new LootFile(folder.Folder, dispatcher, gameLog) : null;
        if (lootFile?.Load(DateTime.UtcNow) is > 0 and var restored) Detail($"Loot de los últimos días cargado del disco: {restored} líneas.");
        CloudExporter? cloud = null;
        CtaSync? cta = null;
        var install = InstallId.LoadOrCreate(InstallId.DefaultPath);

        // arma (o vuelve a armar, después de vincular con Discord) el envío a la web
        void StartCloud(CloudConfig cfg)
        {
            var sender = new CloudSender(cfg, install);
            cta = !opts.NoPublic && opts.PcapFile == null ? new CtaSync(dispatcher, new CtaApi(cfg, install, sender), CtaLog) : null;
            var ctaNow = cta;
            // la party solo se manda con un CTA en curso en la web (inscripción cerrada y sin terminar)
            cloud = new CloudExporter(dispatcher, sender, webLog, detail: Detail)
            {
                SendPublic = !opts.NoPublic,
                PartyWhen = ctaNow == null ? () => false : () => ctaNow.Running
            };
            // en la carpeta temporal se borran las pestañas que la web ya tiene (si se mandan); con --carpeta se guarda todo
            exporter.SkipSentTab = useTemp && cfg.HasKey ? CloudExporter.AlreadySent : null;
            var who = cfg.HasKey ? "vinculado con clave personal: party, estimados y pestañas del banco / cofre"
                : opts.NoPublic ? "sin party ni estimados (--sin-publico)"
                : "party (solo durante un CTA) y estimados; sin clave personal no se mandan las pestañas";
            webLog($"Web Smogg ({new Uri(cfg.Url).Host}): {who}. Solo se manda lo que la web no tiene.");
        }

        if (cloudCfg != null)
        {
            if (opts.ProbeCloud)
            {
                var sender = new CloudSender(cloudCfg, install);
                var r = await sender.PushAsync("est", new System.Text.Json.Nodes.JsonObject { ["items"] = new System.Text.Json.Nodes.JsonObject() }, CancellationToken.None);
                Log(r == PushResult.Ok
                    ? "Prueba OK: la web recibió el envío. Si la party no aparece, entrá a una party en el juego con el programa abierto."
                    : $"Prueba FALLÓ ({r}): {sender.LastError}");
                return r == PushResult.Ok ? 0 : 1;
            }
            StartCloud(cloudCfg);
        }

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
            ReportWritten(exporter.Flush(), party, dispatcher.Siphoned, gameLog, Detail);
            if (cloud != null) await FlushCloud(cloud, webLog, Detail, TimeSpan.FromMinutes(2));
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
        gameLog($"Escuchando {opened} adaptador{(opened == 1 ? "" : "es")} de red. Abrí el juego.");
        if (opts.Diagnostic) Log("Modo diagnóstico: cada 10 s se muestran los puertos UDP más activos por adaptador.");

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        // cerrar la ventana con la X: Windows da unos 5 segundos; se espera a que se guarde y se mande lo último
        using var finished = new ManualResetEventSlim();
        var windowClosed = false;
        using var onClose = PosixSignalRegistration.Create(PosixSignal.SIGHUP, c =>
        {
            c.Cancel = true;
            Volatile.Write(ref windowClosed, true);
            stop.Cancel();
            finished.Wait(TimeSpan.FromSeconds(4.5));
        });

        // teclas en la ventana: L vincula con Discord sin cerrar el programa ni abrir otro archivo
        var interactive = !Console.IsInputRedirected;
        CloudConfig? justLinked = null;
        Task? linking = null;
        void StartLinking()
        {
            if (linking is { IsCompleted: false }) { loginLog("Ya se está vinculando: terminá en el navegador."); return; }
            linking = Task.Run(async () =>
            {
                var cfg = await LinkWithDiscord(stop.Token);
                if (cfg != null) Volatile.Write(ref justLinked, cfg);
            });
        }
        void ShowKeys()
        {
            ConsoleUi.Log("Teclas", "L = vincular con Discord   ·   U = actualizar   ·   A = ayuda   ·   Ctrl+C = salir", ConsoleUi.Kind.Key);
        }

        // U: baja el último Release, cierra mandando y guardando todo como con Ctrl+C, reemplaza este .exe y abre el nuevo
        Updater.Release? available = null;
        string? updateReady = null;
        Task? updating = null;
        void StartUpdate()
        {
            if (updating is { IsCompleted: false }) { updateLog("Ya se está actualizando…"); return; }
            if (exePath == null) { updateLog("Solo se puede actualizar el AlbionRecolector.exe publicado."); return; }
            updating = Task.Run(async () =>
            {
                var latest = await Updater.LatestAsync(updateLog, stop.Token) ?? available;
                if (latest == null) { updateLog("No se pudo saber cuál es la última versión."); return; }
                if (latest.Version <= Updater.Current) { updateLog($"Ya tenés la última versión (v{Version})."); return; }
                updateLog($"Bajando {latest.Tag} ({latest.Size / 1_048_576.0:N1} MB)… el recolector sigue funcionando mientras.");
                var file = await Updater.DownloadAsync(latest, exePath, updateLog, stop.Token);
                if (file == null) return;
                updateLog($"{latest.Tag} lista: se cierra esta versión (manda y guarda lo último) y se abre la nueva.");
                Volatile.Write(ref updateReady, file);
                stop.Cancel();
            });
        }
        if (interactive)
        {
            ShowKeys();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        if (!Console.KeyAvailable) { await Task.Delay(150, stop.Token); continue; }
                        switch (char.ToUpperInvariant(Console.ReadKey(true).KeyChar))
                        {
                            case 'L': StartLinking(); break;
                            case 'U': StartUpdate(); break;
                            case 'A': case 'H': case '?': ShowKeys(); break;
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (InvalidOperationException) { break; }   // sin consola de verdad: no hay teclas
                }
            });
            // al abrir, se fija si hay una versión nueva (sin frenar nada; si no hay internet o el repo es privado, no dice nada)
            if (exePath != null)
            {
                _ = Task.Run(async () =>
                {
                    var latest = await Updater.LatestAsync(Detail, stop.Token);
                    if (latest == null || latest.Version <= Updater.Current) return;
                    available = latest;
                    ConsoleUi.Highlight("Versión", $"Hay una versión nueva: {latest.Tag} (tenés v{Version}). Tocá U para actualizar.", ConsoleUi.Kind.Key);
                });
            }
            // primera vez (nunca se vinculó ni se guardó un enlace): se abre solo el login con Discord
            if (!opts.NoCloud && opts.CloudLink == null && !File.Exists(CloudConfig.DefaultPath))
            {
                loginLog("Todavía no vinculaste el recolector con tu Discord: se abre la web para hacerlo (podés seguir jugando mientras).");
                StartLinking();
            }
        }

        try
        {
            var started = DateTime.UtcNow;
            var lastDiag = started;
            bool warned = false, reportedFirst = false, saidEstimates = false, saidOutdated = false, saidDropped = false, saidSilence = false;
            var lastPacketAt = started;
            int lastTotal = 0;
            var nextRecover = started + RecoverEvery;
            var nextReopen = SilenceBeforeReopen;
            int lastDumpCount = 0, lastGuildList = 0;
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
                if (Interlocked.Exchange(ref justLinked, null) is CloudConfig linkedNow && !opts.NoCloud) StartCloud(linkedNow);
                ReportWritten(exporter.Flush(), party, dispatcher.Siphoned, gameLog, Detail);
                lootFile?.Flush();
                bool outdated;
                lock (dispatcher.Sync)
                {
                    outdated = dispatcher.LooksOutdated;
                    if (loot.Dropped > 0 && !saidDropped)
                    {
                        saidDropped = true;
                        gameLog($"Ojo: se pasó de {LootTracker.MaxLines} líneas de loot; se descartan las más viejas.");
                    }
                    if (dispatcher.Guild.ListVersion != lastGuildList)
                    {
                        lastGuildList = dispatcher.Guild.ListVersion;
                        gameLog($"Lista de {dispatcher.Guild.Guild}: {dispatcher.Guild.MemberCount} miembros, {dispatcher.Guild.OnlineCount} conectados.");
                    }
                }
                if (guildDump != null && guildDump.Count != lastDumpCount)
                {
                    lastDumpCount = guildDump.Count;
                    Log($"Volcado de guild: {guildDump.Count} mensajes guardados ({guildDump.KnownNames} nombres reconocidos).");
                }
                if (cloud != null)
                {
                    await FlushCloud(cloud, webLog, Detail, TimeSpan.FromSeconds(60), stop.Token);
                    if (!saidEstimates && cloud.LastSummary.Estimates > 0)
                    {
                        saidEstimates = true;
                        webLog("Precios estimados: se mandan a la web en segundo plano. No se avisa cada envío (se ven con --detalle).");
                    }
                }
                if (cta != null) await cta.TickAsync(stop.Token);

                if (outdated != saidOutdated)
                {
                    saidOutdated = outdated;
                    if (outdated) ConsoleUi.Highlight("Juego", $"Ojo: llega tráfico de Albion pero no se entiende (v{Version}). Puede que un parche haya cambiado los códigos: "
                        + "buscá una versión nueva del recolector. Mientras tanto no se mandan estimados.", ConsoleUi.Kind.Warn);
                    else gameLog("Los datos del juego se vuelven a leer bien.");
                }

                int total = capture.TotalAlbionPackets;
                var nowUtc = DateTime.UtcNow;
                if (total != lastTotal)
                {
                    if (saidSilence) gameLog("Volvió a llegar tráfico de Albion.");
                    lastTotal = total; lastPacketAt = nowUtc; saidSilence = false; nextReopen = SilenceBeforeReopen;
                }
                if (nowUtc >= nextRecover)
                {
                    nextRecover = nowUtc + RecoverEvery;
                    // sin tráfico hace rato: el adaptador puede haber quedado abierto pero mudo (PC suspendida); como no llega nada,
                    // reabrirlos no hace perder paquetes. Cada vez se espera el doble.
                    var reopenAll = nowUtc - lastPacketAt >= nextReopen;
                    if (reopenAll)
                    {
                        nextReopen *= 2;
                        if (total > 0 && !saidSilence)
                        {
                            saidSilence = true;
                            gameLog("Hace 2 minutos que no llega nada de Albion. Si cerraste el juego es normal; si seguís jugando, se reabren los adaptadores solos.");
                        }
                    }
                    try { capture.Recover(reopenAll, gameLog, Detail); }
                    catch (Exception e) when (e is SharpPcap.PcapException or InvalidOperationException) { Detail($"No se pudieron revisar los adaptadores: {e.Message}"); }
                }
                if (total > 0 && !reportedFirst)
                {
                    reportedFirst = true;
                    gameLog("Llegó tráfico de Albion por: " + string.Join("; ",
                        capture.AlbionPacketsByDevice.Select(d => $"{d.Key} ({d.Value} paquetes)")));
                }
                if (total == 0 && !warned && DateTime.UtcNow - started > TimeSpan.FromSeconds(20))
                {
                    warned = true;
                    gameLog("Aún no llegó ningún paquete de Albion. Si estás en el juego y usás ExitLag u otra VPN, "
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

        Log("Cerrando: se manda y se guarda lo último…");
        // primero el disco: si no alcanza el tiempo para mandar, no se pierde
        lootFile?.Flush();
        ReportWritten(exporter.Flush(closing: true), party, dispatcher.Siphoned, gameLog, Detail);
        var limit = TimeSpan.FromSeconds(Volatile.Read(ref windowClosed) ? 1.5 : 10);
        if (cta != null)
        {
            using var last = new CancellationTokenSource(limit);
            await cta.FinishAsync(last.Token);
        }
        if (cloud != null)
        {
            await FlushCloud(cloud, webLog, Detail, limit);
            ReportWritten(exporter.Flush(closing: true), party, dispatcher.Siphoned, gameLog, Detail); // saca del disco lo que se acaba de mandar
        }
        finished.Set();
        if (Volatile.Read(ref updateReady) is { } downloaded && exePath != null)
        {
            if (Updater.Swap(exePath, downloaded, out var swapErr))
            {
                Updater.Relaunch(exePath, args);
                return 0;
            }
            updateLog($"No se pudo reemplazar el .exe ({swapErr}): sigue la versión de antes. Abrilo de nuevo.");
            Updater.CleanUp(exePath);
            return 1;
        }
        return 0;
    }

    private static string Version => CloudConfig.Version;

    /// <summary>Cada cuánto se revisa si se cayó o apareció un adaptador.</summary>
    private static readonly TimeSpan RecoverEvery = TimeSpan.FromSeconds(15);
    /// <summary>Sin ningún paquete por este tiempo se reabren todos los adaptadores.</summary>
    private static readonly TimeSpan SilenceBeforeReopen = TimeSpan.FromMinutes(2);

    private static async Task FlushCloud(CloudExporter cloud, Action<string> log, Action<string> detail, TimeSpan limit, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await cloud.FlushAsync(cts.Token);
            var s = cloud.LastSummary;
            // las pestañas se avisan siempre; la party ya la avisan "Party (N)" y el CTA, y los estimados pasan todo el
            // tiempo: esos dos, solo con --detalle
            if (s.Tabs > 0) log($"Web ✓ {s.Tabs} pestaña{(s.Tabs == 1 ? "" : "s")} del banco / cofre.");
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
        public bool Update { get; private set; }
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
                    case "--actualizar": o.Update = true; break;
                    case "--web": o.WebUrl = Next(); break;
                    case "--nube-quitar": o.CloudRemove = true; break;
                    default: o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}
