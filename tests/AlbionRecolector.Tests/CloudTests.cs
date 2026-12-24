using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AlbionRecolector.Albion;
using AlbionRecolector.Cloud;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

public class CloudTests
{
    private sealed class Game : IGameData
    {
        public string? ItemName(int index) => null;
        public string? LocationName(string clusterIndex) => null;
    }

    private sealed class FakeSink : ICloudSink
    {
        public List<(string Kind, JsonNode Payload)> Pushed { get; } = new();
        public Queue<PushResult> Script { get; } = new();
        public string LastError { get; private set; } = string.Empty;
        public bool CanSendVaults { get; set; }
        public string FailText { get; set; } = "HTTP 500";
        public HashSet<string>? Tracked { get; set; }
        public int TrackCalls { get; private set; }

        public Task<IReadOnlySet<string>?> TrackedAsync(CancellationToken ct) { TrackCalls++; return Task.FromResult<IReadOnlySet<string>?>(Tracked); }

        public Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct)
        {
            var r = Script.Count > 0 ? Script.Dequeue() : PushResult.Ok;
            LastError = r == PushResult.Ok ? string.Empty : FailText;
            if (r == PushResult.Ok) Pushed.Add((kind, payload.DeepClone()));
            return Task.FromResult(r);
        }
    }

    private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private static (AlbionDispatcher d, CloudExporter cloud, FakeSink sink, Action<TimeSpan> advance) Setup(List<string>? log = null, bool sendPublic = true, Func<bool>? partyWhen = null)
    {
        var now = T0;
        var game = new Game();
        var items = new ItemTracker(game);
        var map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
        var d = new AlbionDispatcher(map, items, new VaultTracker(game, items), new PartyTracker(game), () => now);
        var sink = new FakeSink();
        var cloud = new CloudExporter(d, sink, m => log?.Add(m), () => now, (_, _) => Task.CompletedTask) { SendPublic = sendPublic, PartyWhen = partyWhen };
        return (d, cloud, sink, t => now += t);
    }

    private static string FindRepoFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, name);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(name);
    }

    [Fact]
    public async Task Estimados_primero_todo_en_lotes_y_despues_solo_lo_que_cambia()
    {
        var (d, cloud, sink, advance) = Setup();
        for (int i = 0; i < CloudExporter.EstimateChunk + 10; i++) d.Items.SetEstimate($"T4_ITEM{i:D5}", 1, new Estimate(10_000 + i, T0));

        Assert.Equal(2, await cloud.FlushAsync(default));
        Assert.All(sink.Pushed, p => Assert.Equal("est", p.Kind));
        Assert.Equal(CloudExporter.EstimateChunk, sink.Pushed[0].Payload["items"]!.AsObject().Count);
        Assert.Equal(10, sink.Pushed[1].Payload["items"]!.AsObject().Count);
        var one = sink.Pushed[0].Payload["items"]!["T4_ITEM00000"]!["1"]!.AsArray();
        Assert.Equal(T0.Ticks, one[0]!.GetValue<long>());
        Assert.Equal(10_000, one[1]!.GetValue<long>());

        // sin cambios no manda nada; con un cambio manda solo ese ítem
        advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await cloud.FlushAsync(default));
        d.Items.SetEstimate("T4_ITEM00003", 1, new Estimate(99_999, T0.AddMinutes(1)));
        Assert.Equal(1, await cloud.FlushAsync(default));
        var items = sink.Pushed[^1].Payload["items"]!.AsObject();
        Assert.Single(items);
        Assert.Equal(99_999, items["T4_ITEM00003"]!["1"]![1]!.GetValue<long>());
    }

    [Fact]
    public async Task Las_pestanas_que_la_web_no_sigue_van_una_vez_y_sin_items()
    {
        var (d, cloud, sink, advance) = Setup();
        sink.CanSendVaults = true;
        var vault = d.Vaults.GetOrAddVault("ho-1");
        VaultTab Tab(string name, bool guild) => new() { Guid = Guid.NewGuid(), Name = name, IsGuild = guild, LastUpdate = T0, Items = new() { new SlotItem(300, 7), new SlotItem(0, 0) } };
        var shop = Tab("4-Guild Shop", true); var loot = Tab("Loot 1", true); var bank = Tab("Bank", false);
        vault.Tabs.AddRange(new[] { shop, loot, bank });
        sink.Tracked = new() { "ho-1|" + shop.Guid };
        d.Items.SetEstimate("T4_ITEM1", 1, new Estimate(10_000, T0));

        await cloud.FlushAsync(default);
        Assert.Equal(1, cloud.LastSummary.Tabs);
        Assert.Contains(sink.Pushed, p => p.Kind == "est");                       // los estimados van igual
        var sent = sink.Pushed.Single(p => p.Kind == "vaults").Payload["vaults"]![0]!["VaultContainer"]!.AsArray();
        Assert.Equal(3, sent.Count);
        Assert.Equal(2, sent[0]!["Items"]!.AsArray().Count);
        Assert.Null(sent[0]!["Head"]);
        foreach (var x in new[] { sent[1]!, sent[2]! })
        {
            Assert.True(x["Head"]!.GetValue<bool>());
            Assert.Empty(x["Items"]!.AsArray());
            Assert.Equal(2, x["Slots"]!.GetValue<int>());
        }
        Assert.False(sent[2]!["IsGuild"]!.GetValue<bool>());
        Assert.All(vault.Tabs, t => Assert.True(CloudExporter.AlreadySent(t)));

        // cambia el contenido de una que no se sigue: no se manda nada
        advance(TimeSpan.FromMinutes(1)); sink.Pushed.Clear();
        loot.Items[0] = new SlotItem(301, 9); loot.LastUpdate = T0.AddMinutes(1);
        await cloud.FlushAsync(default);
        Assert.Empty(sink.Pushed);

        // la agregan en la web: va entera, sin tener que abrirla de nuevo
        sink.Tracked.Add("ho-1|" + loot.Guid);
        advance(CloudExporter.TrackEvery);
        await cloud.FlushAsync(default);
        var one = Assert.Single(sink.Pushed.Single().Payload["vaults"]![0]!["VaultContainer"]!.AsArray());
        Assert.Equal("Loot 1", one!["Name"]!.GetValue<string>());
        Assert.Equal(301, one["Items"]![0]!["I"]!.GetValue<int>());

        // sin cambios se pregunta como mucho cada TrackEvery
        var calls = sink.TrackCalls;
        advance(TimeSpan.FromMinutes(1)); await cloud.FlushAsync(default);
        Assert.Equal(calls, sink.TrackCalls);
    }

    private sealed class World : IGameData
    {
        public string? ItemName(int index) => null;
        public string? LocationName(string c) => c switch { "0347" => "Deathwisp Bog", "3007" => "Bank of Martlock", _ => null };
    }

    [Theory]
    [InlineData("6466931c-65a1-4c5d-870b-8724cf2611dc@3007", "ciudad", "Bank of Martlock")]
    [InlineData("@HIDEOUT@0347@91b562f5-ca6f-4df6-afb3-3b2b85db89b1", "ho", "Deathwisp Bog")]
    [InlineData("@ISLAND@91b562f5-ca6f-4df6-afb3-3b2b85db89b1", "isla", null)]
    [InlineData("6466931c-65a1-4c5d-870b-8724cf2611dc@91b562f5-ca6f-4df6-afb3-3b2b85db89b1", null, null)]   // no lo dice: no se adivina
    public void Tipo_y_mapa_del_lugar(string raw, string? kind, string? map)
    {
        var game = new World(); var v = new VaultTracker(game, new ItemTracker(game));
        v.OnVaultInfo(raw, new[] { Guid.NewGuid() }, new[] { "A" }, new[] { "" }, guild: true);
        Assert.Equal(kind, v.Vaults[0].Kind);
        Assert.Equal(map, v.Vaults[0].MapName);
        Assert.Equal(raw, v.Vaults[0].Raw);
    }

    [Fact]
    public async Task Party_y_pestanas_solo_cuando_cambian()
    {
        var (d, cloud, sink, advance) = Setup();
        d.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        var vault = d.Vaults.GetOrAddVault("3007", "Bank of Martlock");
        var tabA = new VaultTab { Guid = Guid.NewGuid(), Name = "Bank", LastUpdate = T0, Items = new() { new SlotItem(300, 7) } };
        var tabB = new VaultTab { Guid = Guid.NewGuid(), Name = "Sin abrir" };   // nunca se abrió: no se manda
        vault.Tabs.Add(tabA);
        vault.Tabs.Add(tabB);

        sink.CanSendVaults = true;
        Assert.Equal(2, await cloud.FlushAsync(default));
        Assert.Equal(new[] { "party", "vaults" }, sink.Pushed.Select(p => p.Kind));
        Assert.Equal("Wuju", sink.Pushed[0].Payload["players"]![0]!["name"]!.GetValue<string>());
        var tabs = sink.Pushed[1].Payload["vaults"]![0]!["VaultContainer"]!.AsArray();
        Assert.Single(tabs);
        Assert.Equal(7, tabs[0]!["Items"]![0]!["Q"]!.GetValue<int>());

        advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await cloud.FlushAsync(default));

        // se volvió a abrir igual: la web ya la tiene, no se repite
        tabA.LastUpdate = T0.AddMinutes(2);
        advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, await cloud.FlushAsync(default));

        // cambió el contenido: se manda
        tabA.LastUpdate = T0.AddMinutes(3);
        tabA.Items = new() { new SlotItem(300, 8) };
        advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal("vaults", sink.Pushed[^1].Kind);

        // igual, pero abierta más de una hora después: se manda para refrescar la fecha
        tabA.LastUpdate = T0.AddMinutes(3) + CloudExporter.VaultRefresh;
        advance(CloudExporter.VaultRefresh);
        Assert.Equal(1, await cloud.FlushAsync(default));
    }

    [Fact]
    public async Task Si_falla_reintenta_con_espera_y_no_pierde_nada()
    {
        var log = new List<string>();
        var (d, cloud, sink, advance) = Setup(log);
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(5_0000, T0));
        sink.Script.Enqueue(PushResult.Retry);

        Assert.Equal(0, await cloud.FlushAsync(default));
        Assert.Contains(log, l => l.Contains("Reintento en 5 s"));

        advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, await cloud.FlushAsync(default));     // todavía en espera
        Assert.Empty(sink.Pushed);

        advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, await cloud.FlushAsync(default));     // lo mismo que no entró
        Assert.Single(sink.Pushed);
        Assert.Contains(log, l => l.Contains("Se recuperó"));
    }

    [Fact]
    public async Task Los_estimados_avisan_el_error_una_sola_vez_aunque_cambie()
    {
        var log = new List<string>();
        var (d, cloud, sink, advance) = Setup(log);
        for (int i = 0; i < 3; i++)
        {
            d.Items.SetEstimate("T4_BAG", 1, new Estimate(5_0000 + i, T0));
            sink.FailText = "error " + i;            // cada vez un error distinto
            sink.Script.Enqueue(PushResult.Retry);
            await cloud.FlushAsync(default);
            advance(TimeSpan.FromMinutes(10));
            await cloud.FlushAsync(default);           // se recupera
            advance(TimeSpan.FromMinutes(1));
        }
        Assert.Single(log, l => l.StartsWith("No se pudo mandar"));
        Assert.Single(log, l => l.StartsWith("Se recuperó"));
    }

    [Fact]
    public void El_resumen_de_la_consola_no_repite_los_estimados()
    {
        var s = new CloudExporter.Summary(true, 2, 1500);
        Assert.Equal("la party, 2 pestañas", s.Describe(withEstimates: false));
        Assert.Equal("la party, 2 pestañas, 1500 estimados", s.ToString());
    }

    [Fact]
    public async Task Clave_rechazada_deja_de_mandar()
    {
        var (d, cloud, sink, advance) = Setup();
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(5_0000, T0));
        sink.Script.Enqueue(PushResult.Fatal);
        await cloud.FlushAsync(default);
        Assert.True(cloud.Disabled);

        advance(TimeSpan.FromHours(1));
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(6_0000, T0.AddHours(1)));
        Assert.Equal(0, await cloud.FlushAsync(default));
        Assert.Empty(sink.Pushed);
    }

    [Fact]
    public void Enlace_ida_y_vuelta_y_rechaza_lo_que_no_sirve()
    {
        var cfg = new CloudConfig("https://abc.supabase.co", "sb_publishable_0123456789abcdef", "smgr_" + new string('a', 48));
        var back = CloudConfig.FromLink(CloudConfig.ToLink(cfg), out _);
        Assert.Equal(cfg, back);
        Assert.Equal("https://abc.supabase.co/rest/v1/rpc/recolector_push", cfg.PushUrl);

        Assert.Null(CloudConfig.FromLink("hola", out var e1)); Assert.NotEmpty(e1);
        Assert.Null(CloudConfig.FromLink("SMGR1.@@@", out _));
        var http = CloudConfig.ToLink(cfg with { Url = "http://abc.supabase.co" });
        Assert.Null(CloudConfig.FromLink(http, out _));      // solo https
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "";
        public string? LastBody;
        public HttpRequestMessage? Last;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request; LastBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }

    [Theory]
    [InlineData(200, "", PushResult.Ok)]
    [InlineData(403, "{\"code\":\"42501\",\"message\":\"clave del recolector inválida\"}", PushResult.Fatal)]
    [InlineData(400, "{\"code\":\"P0001\",\"message\":\"rate_limit\"}", PushResult.Retry)]
    [InlineData(503, "", PushResult.Retry)]
    [InlineData(400, "{\"code\":\"P0001\",\"message\":\"payload demasiado grande\"}", PushResult.Rejected)]
    [InlineData(404, "{\"code\":\"PGRST202\",\"message\":\"no function\"}", PushResult.Rejected)]
    public async Task Respuestas_de_la_web(int status, string body, PushResult expected)
    {
        var h = new StubHandler { Status = (HttpStatusCode)status, Body = body };
        var cfg = new CloudConfig("https://abc.supabase.co", "anon-key-0123456789", "smgr_key-0123456789");
        var install = new InstallId(Guid.Parse("11111111-2222-3333-4444-555555555555"), new string('f', 64));
        var sender = new CloudSender(cfg, install, h);
        Assert.Equal(expected, await sender.PushAsync("vaults", new JsonObject { ["x"] = 1 }, default));
        Assert.Equal("anon-key-0123456789", h.Last!.Headers.GetValues("apikey").Single());
        Assert.EndsWith("/rpc/recolector_push", h.Last.RequestUri!.AbsolutePath);
        Assert.Contains("\"p_kind\":\"vaults\"", h.LastBody);
        Assert.Contains("\"p_key\":\"smgr_key-0123456789\"", h.LastBody);
        Assert.DoesNotContain("p_secret", h.LastBody);
    }

    [Fact]
    public async Task Party_y_estimados_van_por_la_identidad_anonima_y_sin_clave_no_hay_pestanas()
    {
        var h = new StubHandler();
        var install = new InstallId(Guid.Parse("11111111-2222-3333-4444-555555555555"), new string('f', 64));
        var sender = new CloudSender(new CloudConfig("https://abc.supabase.co", "anon-key-0123456789", ""), install, h);
        Assert.False(sender.CanSendVaults);

        Assert.Equal(PushResult.Ok, await sender.PushAsync("est", new JsonObject { ["items"] = new JsonObject() }, default));
        Assert.EndsWith("/rpc/recolector_pub_push", h.Last!.RequestUri!.AbsolutePath);
        Assert.Contains("\"p_install\":\"11111111-2222-3333-4444-555555555555\"", h.LastBody);
        Assert.Contains("\"p_secret\":\"" + new string('f', 64) + "\"", h.LastBody);
        Assert.DoesNotContain("p_key", h.LastBody);

        h.Last = null;
        Assert.Equal(PushResult.Rejected, await sender.PushAsync("vaults", new JsonObject(), default));   // sin clave no sale nada
        Assert.Null(h.Last);
    }

    [Fact]
    public async Task La_party_publica_solo_sale_cuando_PartyWhen_lo_permite()
    {
        var enCta = false;
        var (d, cloud, sink, advance) = Setup(partyWhen: () => enCta);
        d.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        Assert.Equal(0, await cloud.FlushAsync(default));      // sin CTA en curso: nada
        enCta = true; advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal("party", sink.Pushed.Single().Kind);
    }

    [Fact]
    public async Task Sin_clave_personal_no_manda_pestanas_y_con_sin_publico_solo_pestanas()
    {
        var (d, cloud, sink, _) = Setup();
        d.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        d.Vaults.GetOrAddVault("3007", "Bank").Tabs.Add(new VaultTab { Guid = Guid.NewGuid(), Name = "Bank", LastUpdate = T0 });
        Assert.Equal(1, await cloud.FlushAsync(default));                       // sin clave: solo la party
        Assert.Equal("party", sink.Pushed.Single().Kind);

        var (d2, cloud2, sink2, _) = Setup(sendPublic: false);
        d2.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        d2.Items.SetEstimate("T4_BAG", 1, new Estimate(1, T0));
        d2.Vaults.GetOrAddVault("3007", "Bank").Tabs.Add(new VaultTab { Guid = Guid.NewGuid(), Name = "Bank", LastUpdate = T0 });
        sink2.CanSendVaults = true;
        Assert.Equal(1, await cloud2.FlushAsync(default));
        Assert.Equal("vaults", sink2.Pushed.Single().Kind);                     // --sin-publico: ni party ni estimados
    }

    [Fact]
    public async Task Clave_personal_revocada_corta_las_pestanas_pero_no_lo_publico()
    {
        var (d, cloud, sink, advance) = Setup();
        sink.CanSendVaults = true;
        d.Vaults.GetOrAddVault("3007", "Bank").Tabs.Add(new VaultTab { Guid = Guid.NewGuid(), Name = "Bank", LastUpdate = T0 });
        sink.Script.Enqueue(PushResult.Fatal);
        await cloud.FlushAsync(default);
        Assert.True(cloud.VaultsDisabled);
        Assert.False(cloud.Disabled);

        advance(TimeSpan.FromMinutes(1));
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(5, T0));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal("est", sink.Pushed.Single().Kind);
    }

    [Fact]
    public void El_enlace_publico_de_fabrica_es_valido_y_no_trae_clave_personal()
    {
        var cfg = CloudConfig.FromLink(CloudConfig.DefaultPublicLink, out var err);
        Assert.True(cfg != null, err);
        Assert.False(cfg!.HasKey);
        Assert.StartsWith("https://", cfg.Url);
        Assert.EndsWith("/rest/v1/rpc/recolector_pub_push", cfg.PublicPushUrl);
    }

    [Fact]
    public void Enlace_publico_sin_clave_personal_y_identidad_de_la_instalacion()
    {
        var pub = new CloudConfig("https://abc.supabase.co", "sb_publishable_0123456789abcdef", "");
        var back = CloudConfig.FromLink(CloudConfig.ToLink(pub), out _);
        Assert.NotNull(back);
        Assert.False(back!.HasKey);
        Assert.Null(CloudConfig.FromLink(CloudConfig.ToLink(pub with { Key = "corta" }), out _));   // una clave a medias no sirve

        var path = Path.Combine(Path.GetTempPath(), "smogg-inst-" + Guid.NewGuid() + ".json");
        try
        {
            var a = InstallId.LoadOrCreate(path);
            var b = InstallId.LoadOrCreate(path);
            Assert.Equal(a, b);                                   // queda guardada
            Assert.True(a.Secret.Length >= 32);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static VaultTab BigTab(int seed, DateTime at) => new()
    {
        Guid = Guid.NewGuid(),
        Name = $"Tab {seed}",
        LastUpdate = at,
        // 128 casilleros llenos, como una pestaña real del cofre (~3 KB); con ítems de muchos dígitos para que pese
        Items = Enumerable.Range(0, 128).Select(i => new SlotItem(100_000 + seed * 128 + i, 999)).ToList(),
        EstimatedSilver = 123_456_789
    };

    [Fact]
    public async Task Muchas_pestanas_van_en_lotes_chicos_y_llegan_todas()
    {
        var (d, cloud, sink, _) = Setup();
        sink.CanSendVaults = true;
        // 95 pestañas en 6 lugares (lo que mandaba de una y la web cortaba por más de 600 KB)
        for (int i = 0; i < 95; i++) d.Vaults.GetOrAddVault((3000 + i % 6).ToString(), "Banco").Tabs.Add(BigTab(i, T0));

        var n = await cloud.FlushAsync(default);
        Assert.True(n >= 5, $"lotes: {n}");
        Assert.All(sink.Pushed, p =>
        {
            Assert.Equal("vaults", p.Kind);
            Assert.True(p.Payload.ToJsonString().Length <= CloudExporter.VaultBytesChunk + 10_000);
            Assert.True(p.Payload["vaults"]!.AsArray().Sum(v => v!["VaultContainer"]!.AsArray().Count) <= CloudExporter.VaultTabsChunk);
        });
        var guids = sink.Pushed.SelectMany(p => p.Payload["vaults"]!.AsArray().SelectMany(v => v!["VaultContainer"]!.AsArray()))
            .Select(t => t!["Guid"]!.GetValue<string>()).ToList();
        Assert.Equal(95, guids.Distinct().Count());
        Assert.Equal(95, cloud.LastSummary.Tabs);
        Assert.All(d.Vaults.Vaults.SelectMany(v => v.Tabs), t => Assert.True(CloudExporter.AlreadySent(t)));
    }

    [Fact]
    public async Task Si_fallan_las_pestanas_siguen_la_party_y_los_estimados_y_el_error_se_avisa_una_vez()
    {
        var log = new List<string>();
        var (d, cloud, sink, advance) = Setup(log);
        sink.CanSendVaults = true;
        d.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        d.Vaults.GetOrAddVault("3007", "Bank").Tabs.Add(BigTab(1, T0));
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(50_000, T0));

        sink.Script.Enqueue(PushResult.Ok);         // party
        sink.Script.Enqueue(PushResult.Rejected);   // pestañas
        Assert.Equal(2, await cloud.FlushAsync(default));
        Assert.Equal(new[] { "party", "est" }, sink.Pushed.Select(p => p.Kind));
        Assert.Single(log, l => l.StartsWith("No se pudo mandar"));

        // mismo error otra vez: no se repite en la consola
        advance(TimeSpan.FromMinutes(6));
        sink.Script.Enqueue(PushResult.Rejected);
        Assert.Equal(0, await cloud.FlushAsync(default));
        Assert.Single(log, l => l.StartsWith("No se pudo mandar"));

        advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal("vaults", sink.Pushed[^1].Kind);
        Assert.Contains(log, l => l.Contains("Se recuperó"));
    }

    [Fact]
    public async Task Estimado_con_el_mismo_valor_no_se_repite_hasta_6_horas()
    {
        var (d, cloud, sink, advance) = Setup();
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(50_000, T0));
        Assert.Equal(1, await cloud.FlushAsync(default));

        advance(TimeSpan.FromMinutes(1));
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(50_000, T0.AddMinutes(1)));   // mismo valor, visto de nuevo
        Assert.Equal(0, await cloud.FlushAsync(default));

        advance(CloudExporter.EstimateRefresh);
        d.Items.SetEstimate("T4_BAG", 1, new Estimate(50_000, T0 + CloudExporter.EstimateRefresh + TimeSpan.FromMinutes(1)));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal(2, sink.Pushed.Count);
    }

    [Fact]
    public async Task En_la_carpeta_temporal_queda_solo_lo_pendiente_y_al_reabrir_no_se_repite_nada()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smogg-test-" + Guid.NewGuid());
        try
        {
            var (d, cloud, sink, advance) = Setup();
            sink.CanSendVaults = true;
            var folder = new Export.SmoggFolder(dir);
            var exporter = new Export.SmoggExporter(d, folder, _ => { }) { SkipSentTab = CloudExporter.AlreadySent };
            var vault = d.Vaults.GetOrAddVault("3007", "Bank");
            vault.Tabs.Add(BigTab(1, T0));
            vault.Tabs.Add(BigTab(2, T0));
            d.Items.SetEstimate("T4_BAG", 1, new Estimate(50_000, T0));
            d.Vaults.Changed = true;

            exporter.Flush();
            Assert.Contains("Tab 1", File.ReadAllText(Path.Combine(dir, Export.SmoggFolder.VaultsFile)));

            Assert.Equal(2, await cloud.FlushAsync(default));      // pestañas + estimados
            exporter.Flush();
            var vaultsJson = File.ReadAllText(Path.Combine(dir, Export.SmoggFolder.VaultsFile));
            Assert.DoesNotContain("Tab ", vaultsJson);           // lo enviado se borró del disco
            Assert.Contains("\"SV\":50000", File.ReadAllText(Path.Combine(dir, Export.SmoggFolder.EstimatesFile)));

            // se cierra y se vuelve a abrir el programa: no hay nada para mandar
            var (d2, cloud2, sink2, _) = Setup();
            sink2.CanSendVaults = true;
            folder.LoadInto(d2.Items, d2.Vaults, _ => { });
            Assert.Equal(0, await cloud2.FlushAsync(default));
            Assert.Empty(sink2.Pushed);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Los_codigos_vienen_adentro_del_programa()
    {
        var embedded = ProtocolMap.LoadEmbedded();
        var file = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
        Assert.Equal(file.UdpPorts, embedded.UdpPorts);
        Assert.Equal(file.SyncedWithSa, embedded.SyncedWithSa);
    }
}
