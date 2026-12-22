using System.Text.Json.Nodes;
using AlbionRecolector.Albion;
using AlbionRecolector.Cloud;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

/// <summary>Energía sifonada a la web (kind "embo"): filas pendientes, tramos vistos enteros y lotes.</summary>
public class EmboCloudTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc);
    private static long At(double hoursBefore) => (T0 - TimeSpan.FromHours(hoursBefore)).Ticks;

    private sealed class Game : IGameData
    {
        public string? ItemName(int index) => null;
        public string? LocationName(string clusterIndex) => null;
    }

    private sealed class Sink : ICloudSink
    {
        public List<(string Kind, JsonNode Payload)> Pushed { get; } = new();
        public Queue<PushResult> Script { get; } = new();
        public string LastError { get; private set; } = string.Empty;
        public bool CanSendVaults { get; set; } = true;

        public Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct)
        {
            var r = Script.Count > 0 ? Script.Dequeue() : PushResult.Ok;
            LastError = r == PushResult.Ok ? string.Empty : "HTTP 401";
            if (r == PushResult.Ok) Pushed.Add((kind, payload.DeepClone()));
            return Task.FromResult(r);
        }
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

    private static (SiphonedTracker s, CloudExporter cloud, Sink sink, Action<TimeSpan> advance) Setup()
    {
        var now = T0;
        var game = new Game();
        var items = new ItemTracker(game);
        var map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
        var tab = map.Constant("pestanaEnergiaSifonada");
        var s = new SiphonedTracker(tab);
        var d = new AlbionDispatcher(map, items, new VaultTracker(game, items), new PartyTracker(game), () => now, s);
        var sink = new Sink();
        var cloud = new CloudExporter(d, sink, _ => { }, () => now, (_, _) => Task.CompletedTask) { SendPublic = false };
        s.OnRequest(tab);
        return (s, cloud, sink, t => now += t);
    }

    [Fact]
    public void Las_paginas_seguidas_alargan_el_tramo_y_una_lectura_nueva_abre_otro()
    {
        var (s, _, _, _) = Setup();
        // primera página (la más nueva): el tramo termina al abrir el log
        s.OnLogs(new[] { "Ana", "Bob" }, new long[] { 10_0000, -5_0000 }, new[] { At(1), At(5) }, "Smogg", T0);
        Assert.Equal(new[] { new SiphonedWindow("Smogg", At(5), T0.Ticks) }, s.PendingWindows());
        // página siguiente, un minuto después: el tramo llega más atrás (y no quedan dos)
        s.OnLogs(new[] { "Ana" }, new long[] { 3_0000 }, new[] { At(30) }, "Smogg", T0.AddMinutes(1));
        Assert.Equal(new[] { new SiphonedWindow("Smogg", At(30), T0.Ticks) }, s.PendingWindows());
        // otra lectura, de la otra guild, más tarde: otro tramo
        s.OnLogs(new[] { "Cid" }, new long[] { 2_0000 }, new[] { At(2) }, "Smogged", T0.AddMinutes(10));
        Assert.Equal(2, s.PendingWindows().Count);
        // sin guild conocida no hay tramo (la fila se guarda igual en el archivo)
        s.OnLogs(new[] { "Dan" }, new long[] { 1_0000 }, new[] { At(3) }, "", T0.AddMinutes(20));
        Assert.Equal(2, s.PendingWindows().Count);
    }

    [Fact]
    public async Task Se_mandan_solo_las_filas_con_guild_y_recientes_y_una_sola_vez()
    {
        var (s, cloud, sink, advance) = Setup();
        s.OnLogs(new[] { "Ana", "Bob", "Viejo" }, new long[] { 10_0000, -5_0000, 1_0000 }, new[] { At(1), At(2), At(24 * 12) }, "Smogg", T0);
        s.OnLogs(new[] { "SinGuild" }, new long[] { 4_0000 }, new[] { At(3) }, null, T0);
        Assert.Equal(1, await cloud.FlushAsync(CancellationToken.None));
        var (kind, payload) = Assert.Single(sink.Pushed);
        Assert.Equal("embo", kind);
        var rows = payload["rows"]!.AsArray();
        Assert.Equal(new[] { "Bob", "Ana" }, rows.Select(r => r!["p"]!.ToString()));
        Assert.Equal("Smogg", rows[0]!["g"]!.ToString());
        Assert.Equal(T0.AddHours(-2).ToString("yyyy-MM-dd HH:mm:ss"), rows[0]!["t"]!.ToString());
        Assert.Equal(-5, rows[0]!["a"]!.GetValue<long>());
        var w = Assert.Single(payload["windows"]!.AsArray());
        Assert.Equal(T0.ToString("yyyy-MM-dd HH:mm:ss"), w!["t"]!.ToString());
        Assert.Equal(2, cloud.LastSummary.Embo);
        advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await cloud.FlushAsync(CancellationToken.None));          // nada nuevo
        Assert.Empty(s.PendingRows(T0, CloudExporter.EmboMaxAge));
        Assert.Empty(s.PendingWindows());
    }

    [Fact]
    public async Task Sin_clave_personal_no_se_manda_y_si_la_rechazan_se_deja_de_mandar()
    {
        var (s, cloud, sink, advance) = Setup();
        sink.CanSendVaults = false;
        s.OnLogs(new[] { "Ana" }, new long[] { 10_0000 }, new[] { At(1) }, "Smogg", T0);
        Assert.Equal(0, await cloud.FlushAsync(CancellationToken.None));
        Assert.Empty(sink.Pushed);
        sink.CanSendVaults = true;
        sink.Script.Enqueue(PushResult.Fatal);
        await cloud.FlushAsync(CancellationToken.None);
        Assert.True(cloud.VaultsDisabled);
        advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await cloud.FlushAsync(CancellationToken.None));
        Assert.Single(s.PendingRows(T0, CloudExporter.EmboMaxAge));               // no se marcó como enviada
    }

    [Fact]
    public async Task Muchas_filas_van_en_lotes_y_los_tramos_en_el_ultimo()
    {
        var (s, cloud, sink, _) = Setup();
        var n = CloudExporter.EmboRowsChunk * 2 + 10;
        s.OnLogs(Enumerable.Range(0, n).Select(i => "P" + i).ToArray(), Enumerable.Repeat(1_0000L, n).ToArray(),
                 Enumerable.Range(0, n).Select(i => At(1) - i * TimeSpan.TicksPerSecond).ToArray(), "Smogged", T0);
        Assert.Equal(3, await cloud.FlushAsync(CancellationToken.None));
        Assert.Equal(new[] { CloudExporter.EmboRowsChunk, CloudExporter.EmboRowsChunk, 10 }, sink.Pushed.Select(p => p.Payload["rows"]!.AsArray().Count));
        Assert.Equal(new[] { 0, 0, 1 }, sink.Pushed.Select(p => p.Payload["windows"]!.AsArray().Count));
    }
}
