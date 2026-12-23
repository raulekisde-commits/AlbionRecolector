using AlbionRecolector.Albion;
using AlbionRecolector.Cloud;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

public class LootTests
{
    private static readonly ProtocolMap Map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
    private static readonly DateTime T0 = new(2026, 12, 14, 20, 0, 0, DateTimeKind.Utc);

    private sealed class FakeGame : IGameData
    {
        public string? ItemName(int index) => index == 1841 ? "T6_PLANKS@1" : index == 1842 ? "T4_BAG" : null;
        public string? ItemEnglishName(int index) => index == 1841 ? "Elder's Planks" : null;
        public string? LocationName(string clusterIndex) => null;
    }

    private static string FindRepoFile(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, name);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(name);
    }

    private sealed class Rig
    {
        public DateTime Now = T0;
        public AlbionDispatcher D = null!;
        public PhotonPacketParser Parser = null!;
        public LootTracker Loot = null!;

        public Rig()
        {
            var game = new FakeGame();
            var items = new ItemTracker(game);
            Loot = new LootTracker(game, Map.ServerRegion);
            D = new AlbionDispatcher(Map, items, new VaultTracker(game, items), new PartyTracker(game), () => Now, loot: Loot);
            Parser = new PhotonPacketParser(D.OnMessage);
        }

        public void Send(string name, Dictionary<string, object?> values)
        {
            var def = Map.Event(name);
            var p = new Dictionary<byte, object?>();
            foreach (var (k, v) in values) p[def[k]] = v;
            p[Map.EventCodeParam] = def.Code;
            Parser.ReceiveUdpPayload(PhotonWriter.Packet(PhotonWriter.Event(1, p)));
        }
    }

    [Fact]
    public void ProtocolMap_trae_el_loot_y_la_region()
    {
        Assert.Equal(278, Map.Event("OtherGrabbedLoot").Code);
        Assert.Equal("West", Map.ServerRegion);
        Assert.Equal(8, Map.Event("NewCharacter")["guild"]);
        Assert.Equal(51, Map.Event("NewCharacter")["alianza"]);
    }

    [Fact]
    public void GameData_lee_el_nombre_en_ingles()
    {
        var names = GameData.ParseItemNames("   1: UNIQUE_HIDEOUT     : Hideout Construction Kit\n   2: T4_BAG\n");
        Assert.Equal("Hideout Construction Kit", names[1]);
        Assert.False(names.ContainsKey(2));
    }

    [Fact]
    public void Lee_el_loot_con_guild_y_alianza_y_salta_la_plata()
    {
        var r = new Rig();
        r.Send("NewCharacter", new() { ["objectId"] = 20L, ["nombre"] = "Bruno", ["guild"] = "Dies Irae", ["alianza"] = "DIES" });
        r.Send("OtherGrabbedLoot", new() { ["objectId"] = 424L, ["deQuien"] = "Enemigo", ["quien"] = "Bruno", ["esPlata"] = false, ["item"] = 1841, ["cantidad"] = 3 });
        r.Send("OtherGrabbedLoot", new() { ["objectId"] = 6436L, ["quien"] = "Bruno", ["esPlata"] = true, ["cantidad"] = 1550115 });
        r.Send("OtherGrabbedLoot", new() { ["objectId"] = 1L, ["deQuien"] = "Bruno", ["quien"] = "Otro", ["esPlata"] = false, ["item"] = 1842, ["cantidad"] = 1 });

        var lines = r.Loot.Pending(0, DateTime.MinValue);
        Assert.Equal(2, lines.Count);
        var l = lines[0];
        Assert.Equal(("DIES", "Dies Irae", "Bruno"), (l.ByAlliance, l.ByGuild, l.ByName));
        Assert.Equal(("T6_PLANKS@1", "Elder's Planks", 3), (l.ItemId, l.ItemName, l.Quantity));
        Assert.Equal(("", "", "Enemigo", "West"), (l.FromAlliance, l.FromGuild, l.FromName, l.Region));
        // sin nombre en inglés usa el id; de quién viene lo toma de lo que se sabe de Bruno
        Assert.Equal("T4_BAG", lines[1].ItemName);
        Assert.Equal("Dies Irae", lines[1].FromGuild);
    }

    [Fact]
    public void Los_numeros_de_linea_crecen_y_no_se_repiten_entre_corridas()
    {
        var game = new FakeGame();
        var a = new LootTracker(game, "West");
        a.OnLoot("x", "y", false, 1841, 1, T0);
        a.OnLoot("x", "y", false, 1841, 1, T0); // misma décima de segundo
        var b = new LootTracker(game, "West"); // corrida nueva, un minuto después
        b.OnLoot("x", "y", false, 1841, 1, T0.AddMinutes(1));
        var n = a.Pending(0, DateTime.MinValue).Select(l => l.N).ToList();
        Assert.True(n[1] > n[0]);
        Assert.True(b.Pending(0, DateTime.MinValue)[0].N > n[1]);
    }

    private sealed class FakeApi : ISmoggApi
    {
        public ActiveCta Active = new(ActiveCta.None, "", 0, null);
        public int Registered;
        public List<List<LootLine>> Loot = new();
        public List<List<string>> Parties = new();
        public bool Fail;
        public string? Reason;

        public Task RegisterAsync(CancellationToken ct) { Registered++; return Task.CompletedTask; }
        public Task<ActiveCta> ActiveCtaAsync(CancellationToken ct) =>
            Fail ? throw new HttpRequestException("sin red") : Task.FromResult(Active);
        public Task<(int, string?)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct)
        {
            if (Reason != null) return Task.FromResult((0, (string?)Reason));
            Loot.Add(lines.ToList());
            return Task.FromResult((lines.Count, (string?)null));
        }
        public Task<string?> PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct)
        { Parties.Add(players.ToList()); return Task.FromResult<string?>(null); }
        public List<(string Guild, bool Full, List<PresenceChange> Rows)> Presence = new();
        public string? PresenceReason;
        public Task<(int, string?)> PushPresenceAsync(ActiveCta cta, string guild, bool full, IReadOnlyList<PresenceChange> rows, CancellationToken ct)
        {
            if (PresenceReason != null) return Task.FromResult((0, (string?)PresenceReason));
            Presence.Add((guild, full, rows.ToList()));
            return Task.FromResult((rows.Count, (string?)null));
        }
    }

    // ---------- conectados de la guild ----------

    private static void GuildList(Rig r, string guild, string[] names, bool[] online) =>
        r.Send("GuildInfo", new() { ["guild"] = guild, ["alianza"] = "TIMBA", ["nombres"] = names, ["conectados"] = online.Cast<object>().ToArray(),
                                    ["ultimaVez"] = names.Select(_ => r.Now.Ticks).ToArray() });

    private static void MemberUpdated(Rig r, string name, bool online)
    {
        var v = new Dictionary<string, object?> { ["guid"] = Guid.NewGuid().ToByteArray(), ["nombre"] = name, ["hora"] = r.Now.Ticks };
        if (online) v["conectado"] = true;     // al desconectarse el parámetro no viene
        r.Send("GuildMemberUpdated", v);
    }

    [Fact]
    public void Lee_la_lista_de_la_guild_y_las_conexiones()
    {
        var r = new Rig();
        r.Send("GuildInfo", new() { ["guild"] = "Smogg", ["alianza"] = "TIMBA" });           // versión corta: solo la guild
        Assert.Equal("Smogg", r.D.Guild.Guild);
        Assert.Null(r.D.Guild.ListAtUtc);

        GuildList(r, "Smogg", new[] { "Daitza", "NicoVian", "ABUGIGINA" }, new[] { false, true, true });
        Assert.Equal(new[] { "ABUGIGINA", "NicoVian" }, r.D.Guild.OnlineNames);

        MemberUpdated(r, "ABUGIGINA", true);       // sigue conectado (otra novedad): no es un cambio
        MemberUpdated(r, "NicoVian", false);
        MemberUpdated(r, "Daitza", true);
        Assert.Equal(new[] { "ABUGIGINA", "Daitza" }, r.D.Guild.OnlineNames);
        var changes = r.D.Guild.Pending(3);
        Assert.Equal(new[] { ("NicoVian", false), ("Daitza", true) }, changes.Select(c => (c.Name, c.Online)));
        Assert.All(changes, c => Assert.Equal("Smogg", c.Guild));
    }

    [Fact]
    public async Task Manda_los_conectados_desde_la_inscripcion_y_despues_cada_cambio()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Signups, "g1", 7, T0) };
        var sync = new CtaSync(r.D, api, _ => { }, () => r.Now);
        GuildList(r, "Smogged", new[] { "A", "B" }, new[] { true, false });

        await sync.TickAsync(default);              // con la inscripción abierta ya se manda (skippers momentáneos)
        var first = Assert.Single(api.Presence);
        Assert.True(first.Full);
        Assert.Equal("Smogged", first.Guild);
        Assert.Equal(2, first.Rows.Count);

        api.Active = api.Active with { Phase = ActiveCta.Running };
        r.Now = T0.AddMinutes(2);
        await sync.TickAsync(default);
        Assert.Single(api.Presence);               // al cerrar no se repite la lista

        MemberUpdated(r, "B", true);
        r.Now = T0.AddMinutes(4);
        await sync.TickAsync(default);
        Assert.Equal(2, api.Presence.Count);
        Assert.False(api.Presence[1].Full);
        Assert.Equal(("B", true), (api.Presence[1].Rows.Single().Name, api.Presence[1].Rows.Single().Online));

        r.Now = T0.AddMinutes(6);
        await sync.TickAsync(default);
        Assert.Equal(2, api.Presence.Count);       // nada nuevo

        MemberUpdated(r, "A", false);
        api.Active = api.Active with { Phase = ActiveCta.Ended };
        r.Now = T0.AddMinutes(8);
        await sync.TickAsync(default);
        r.Now = T0.AddMinutes(10);
        await sync.TickAsync(default);
        Assert.Equal(3, api.Presence.Count);       // el último cambio sale una sola vez al terminar
    }

    [Fact]
    public async Task Sin_lista_manda_solo_los_cambios()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Running, "g1", 7, T0) };
        var sync = new CtaSync(r.D, api, _ => { }, () => r.Now);
        r.Send("GuildInfo", new() { ["guild"] = "Smogg" });
        MemberUpdated(r, "Daitza", true);
        await sync.TickAsync(default);
        var p = Assert.Single(api.Presence);
        Assert.False(p.Full);
        Assert.Equal("Daitza", p.Rows.Single().Name);
    }

    [Fact]
    public async Task Avisa_que_arranca_el_log_de_CTA_al_cerrar_la_inscripcion_y_cuando_termina()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Signups, "g1", 7, T0) };
        var logs = new List<string>();
        var sync = new CtaSync(r.D, api, logs.Add, () => r.Now);

        await sync.TickAsync(default);
        Assert.Contains(logs, l => l.Contains("inscripción abierta"));
        Assert.DoesNotContain(CtaSync.CtaStartedMessage, logs);
        Assert.False(sync.Running);

        api.Active = api.Active with { Phase = ActiveCta.Running };
        r.Now = T0.AddMinutes(2);
        await sync.TickAsync(default);
        Assert.True(sync.Running);
        Assert.Single(logs, CtaSync.CtaStartedMessage);

        r.Now = T0.AddMinutes(4);
        await sync.TickAsync(default);
        Assert.Single(logs, CtaSync.CtaStartedMessage);     // una sola vez por CTA

        api.Active = api.Active with { Phase = ActiveCta.Ended };
        r.Now = T0.AddMinutes(6);
        await sync.TickAsync(default);
        Assert.Single(logs, CtaSync.CtaEndedMessage);
        Assert.DoesNotContain(logs, l => l.Contains("registrada"));   // sin ruido al arrancar
    }

    [Fact]
    public async Task Abierto_con_el_CTA_en_curso_tambien_avisa_que_arranca_el_log()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Running, "g1", 7, T0) };
        var logs = new List<string>();
        await new CtaSync(r.D, api, logs.Add, () => r.Now).TickAsync(default);
        Assert.Equal(new[] { CtaSync.CtaStartedMessage }, logs);
    }

    [Fact]
    public async Task Manda_el_loot_cada_12_minutos_y_al_terminar_sin_repetir()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Running, "g1", 7, T0.AddMinutes(-30)) };
        var logs = new List<string>();
        var sync = new CtaSync(r.D, api, logs.Add, () => r.Now);

        r.Loot.OnLoot("m", "Bruno", false, 1841, 1, r.Now);
        await sync.TickAsync(default);
        Assert.Equal(1, api.Registered);
        Assert.Empty(api.Loot); // todavía no pasaron 12 minutos

        r.Now = T0.AddMinutes(13);
        r.Loot.OnLoot("m", "Bruno", false, 1842, 2, r.Now);
        await sync.TickAsync(default);
        Assert.Single(api.Loot);
        Assert.Equal(2, api.Loot[0].Count);

        r.Now = T0.AddMinutes(15);
        await sync.TickAsync(default);
        Assert.Single(api.Loot); // nada nuevo

        r.Loot.OnLoot("m", "Bruno", false, 1842, 5, r.Now);
        api.Active = api.Active with { Phase = ActiveCta.Ended };
        r.Now = T0.AddMinutes(17);
        await sync.TickAsync(default);
        Assert.Equal(2, api.Loot.Count);
        Assert.Equal(new[] { 5 }, api.Loot[1].Select(l => l.Quantity));

        r.Now = T0.AddMinutes(19);
        await sync.TickAsync(default);
        Assert.Equal(2, api.Loot.Count); // el envío final es uno solo
    }

    [Fact]
    public async Task No_manda_loot_en_inscripciones_y_manda_la_party_cuando_cambia()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Signups, "g1", 7, T0) };
        var sync = new CtaSync(r.D, api, _ => { }, () => r.Now);

        r.Loot.OnLoot("m", "Bruno", false, 1841, 1, r.Now);
        await sync.TickAsync(default);
        r.Now = T0.AddMinutes(20);
        await sync.TickAsync(default);
        Assert.Empty(api.Loot);
        Assert.Empty(api.Parties); // party vacía y nunca mandada: no hay nada que decir

        var me = Guid.NewGuid();
        r.D.Party.OnPartyJoined(new[] { me }, new[] { "Wuju" }, r.Now);
        r.Now = T0.AddMinutes(22);
        await sync.TickAsync(default);
        Assert.Empty(api.Parties);   // en inscripciones no se manda la party
        Assert.False(sync.Running);

        api.Active = api.Active with { Phase = ActiveCta.Running };
        r.Now = T0.AddMinutes(24);
        await sync.TickAsync(default);
        await sync.TickAsync(default);
        Assert.True(sync.Running);
        Assert.Single(api.Parties);
        Assert.Equal(new[] { "Wuju" }, api.Parties[0]);

        api.Active = api.Active with { Phase = ActiveCta.Ended };
        r.D.Party.OnPartyJoined(new[] { me, Guid.NewGuid() }, new[] { "Wuju", "Otro" }, r.Now);
        r.Now = T0.AddMinutes(26);
        await sync.TickAsync(default);
        Assert.False(sync.Running);
        Assert.Single(api.Parties);  // terminado: tampoco
    }

    [Fact]
    public async Task Sin_red_reintenta_y_sin_CTA_no_manda_nada()
    {
        var r = new Rig();
        var api = new FakeApi { Fail = true };
        var sync = new CtaSync(r.D, api, _ => { }, () => r.Now);
        r.Loot.OnLoot("m", "Bruno", false, 1841, 1, r.Now);

        await sync.TickAsync(default); // falla pero no revienta
        api.Fail = false;
        await sync.TickAsync(default); // sin CTA activo
        Assert.Empty(api.Loot);

        api.Active = new ActiveCta(ActiveCta.Ended, "g1", 7, T0.AddHours(-1));
        r.Now = T0.AddMinutes(2);
        await sync.TickAsync(default);
        Assert.Single(api.Loot);
    }

    [Fact]
    public async Task Si_la_web_no_toma_el_loot_se_reintenta_despues()
    {
        var r = new Rig();
        var api = new FakeApi { Active = new ActiveCta(ActiveCta.Running, "g1", 7, T0.AddMinutes(-5)), Reason = "signups" };
        var sync = new CtaSync(r.D, api, _ => { }, () => r.Now);
        r.Loot.OnLoot("m", "Bruno", false, 1841, 1, r.Now);

        r.Now = T0.AddMinutes(13);
        await sync.TickAsync(default);
        Assert.Empty(api.Loot);

        api.Reason = null;
        r.Now = T0.AddMinutes(26);
        await sync.TickAsync(default);
        Assert.Single(api.Loot);
    }
}
