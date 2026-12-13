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

        public Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct)
        {
            var r = Script.Count > 0 ? Script.Dequeue() : PushResult.Ok;
            LastError = r == PushResult.Ok ? string.Empty : "HTTP 500";
            if (r == PushResult.Ok) Pushed.Add((kind, payload.DeepClone()));
            return Task.FromResult(r);
        }
    }

    private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

    private static (AlbionDispatcher d, CloudExporter cloud, FakeSink sink, Action<TimeSpan> advance) Setup(List<string>? log = null)
    {
        var now = T0;
        var game = new Game();
        var items = new ItemTracker(game);
        var map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
        var d = new AlbionDispatcher(map, items, new VaultTracker(game, items), new PartyTracker(game), () => now);
        var sink = new FakeSink();
        var cloud = new CloudExporter(d, sink, m => log?.Add(m), () => now, (_, _) => Task.CompletedTask);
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
    public async Task Party_y_pestanas_solo_cuando_cambian()
    {
        var (d, cloud, sink, advance) = Setup();
        d.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "Wuju" }, T0);
        var vault = d.Vaults.GetOrAddVault("3007", "Bank of Martlock");
        var tabA = new VaultTab { Guid = Guid.NewGuid(), Name = "Bank", LastUpdate = T0, Items = new() { new SlotItem(300, 7) } };
        var tabB = new VaultTab { Guid = Guid.NewGuid(), Name = "Sin abrir" };   // nunca se abrió: no se manda
        vault.Tabs.Add(tabA);
        vault.Tabs.Add(tabB);

        Assert.Equal(2, await cloud.FlushAsync(default));
        Assert.Equal(new[] { "party", "vaults" }, sink.Pushed.Select(p => p.Kind));
        Assert.Equal("Wuju", sink.Pushed[0].Payload["players"]![0]!["name"]!.GetValue<string>());
        var tabs = sink.Pushed[1].Payload["vaults"]![0]!["VaultContainer"]!.AsArray();
        Assert.Single(tabs);
        Assert.Equal(7, tabs[0]!["Items"]![0]!["Q"]!.GetValue<int>());

        advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await cloud.FlushAsync(default));

        tabA.LastUpdate = T0.AddMinutes(2);
        advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await cloud.FlushAsync(default));
        Assert.Equal("vaults", sink.Pushed[^1].Kind);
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
        var sender = new CloudSender(cfg, h);
        Assert.Equal(expected, await sender.PushAsync("party", new JsonObject { ["x"] = 1 }, default));
        Assert.Equal("anon-key-0123456789", h.Last!.Headers.GetValues("apikey").Single());
        Assert.Contains("\"p_kind\":\"party\"", h.LastBody);
        Assert.Contains("\"p_key\":\"smgr_key-0123456789\"", h.LastBody);
    }
}
