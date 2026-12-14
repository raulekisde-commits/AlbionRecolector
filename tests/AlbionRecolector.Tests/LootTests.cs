using AlbionRecolector.Albion;
using AlbionRecolector.Export;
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
            D = new AlbionDispatcher(Map, items, new VaultTracker(game, items), new PartyTracker(game), () => Now, Loot);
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

        public Task RegisterAsync(SmoggFolder.PartyDto party, CancellationToken ct) { Registered++; return Task.CompletedTask; }
        public Task<ActiveCta> ActiveCtaAsync(CancellationToken ct) =>
            Fail ? throw new HttpRequestException("sin red") : Task.FromResult(Active);
        public Task<(int, string?)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct)
        {
            if (Reason != null) return Task.FromResult((0, (string?)Reason));
            Loot.Add(lines.ToList());
            return Task.FromResult((lines.Count, (string?)null));
        }
        public Task PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct)
        { Parties.Add(players.ToList()); return Task.CompletedTask; }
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
        await sync.TickAsync(default);
        Assert.Single(api.Parties);
        Assert.Equal(new[] { "Wuju" }, api.Parties[0]);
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
