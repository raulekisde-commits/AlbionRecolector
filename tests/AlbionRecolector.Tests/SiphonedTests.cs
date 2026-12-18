using AlbionRecolector.Albion;
using AlbionRecolector.Export;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

public class SiphonedTests
{
    private static readonly ProtocolMap Map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));
    private static readonly MessageDef Op = Map.Operation("GetGuildAccountLogs");
    private static readonly int EnergyTab = Map.Constant("pestanaEnergiaSifonada");

    private static string FindRepoFile(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, name);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(name);
    }

    private sealed class NoGame : IGameData
    {
        public string? ItemName(int index) => null;
        public string? LocationName(string clusterIndex) => null;
    }

    private static (AlbionDispatcher d, PhotonPacketParser parser) Setup()
    {
        var game = new NoGame();
        var items = new ItemTracker(game);
        var d = new AlbionDispatcher(Map, items, new VaultTracker(game, items), new PartyTracker(game), () => new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc));
        return (d, new PhotonPacketParser(d.OnMessage));
    }

    private static byte[] Request(int tab) =>
        PhotonWriter.Packet(PhotonWriter.Request(1, new() { [Op["pestana"]] = tab, [Map.OperationCodeParam] = Op.Code }));

    private static byte[] Response(string[] users, long[] qty, long[] ticks) =>
        PhotonWriter.Packet(PhotonWriter.Response(1, new()
        {
            [Op["usuarios"]] = users, [Op["cantidades"]] = qty, [Op["fechas"]] = ticks, [Map.OperationCodeParam] = Op.Code
        }));

    private static long T(int h, int m, int s) => new DateTime(2026, 12, 12, h, m, s, DateTimeKind.Utc).Ticks;

    [Fact]
    public void Solo_toma_la_pestana_de_energia_y_junta_las_paginas_sin_repetir()
    {
        var (d, parser) = Setup();

        // otra pestaña (plata): se ignora
        parser.ReceiveUdpPayload(Request(EnergyTab + 1));
        parser.ReceiveUdpPayload(Response(new[] { "Plata" }, new long[] { 5_0000 }, new[] { T(1, 0, 0) }));
        Assert.Empty(d.Siphoned.Entries);

        parser.ReceiveUdpPayload(Request(EnergyTab));
        // página 1: lo más nuevo primero, con un retiro (cantidad negativa)
        parser.ReceiveUdpPayload(Response(new[] { "Bruno", "Wuju" }, new long[] { -100_0000, 250_0000 }, new[] { T(12, 0, 0), T(11, 0, 0) }));
        // se vuelve a abrir el log: la misma página y una página más vieja
        parser.ReceiveUdpPayload(Response(new[] { "Bruno", "Wuju", "Ana" }, new long[] { -100_0000, 250_0000, 7_0000 }, new[] { T(12, 0, 0), T(11, 0, 0), T(9, 30, 5) }));

        var all = d.Siphoned.Snapshot();
        Assert.Equal(3, all.Count);
        Assert.Equal(new[] { "Ana", "Wuju", "Bruno" }, all.Select(e => e.Player));       // de la más vieja a la más nueva
        Assert.Equal(new long[] { 7, 250, -100 }, all.Select(e => e.Amount));
    }

    [Fact]
    public void El_log_de_7_dias_usa_la_otra_operacion_y_tambien_se_guarda()
    {
        var (d, parser) = Setup();
        var big = Map.Operation("GetGuildAccountLogsLargeAmount");
        parser.ReceiveUdpPayload(PhotonWriter.Packet(PhotonWriter.Request(1, new() { [big["pestana"]] = EnergyTab, [Map.OperationCodeParam] = big.Code })));
        parser.ReceiveUdpPayload(PhotonWriter.Packet(PhotonWriter.Response(1, new()
        {
            [big["usuarios"]] = new[] { "Wuju", "Ana" }, [big["cantidades"]] = new long[] { 30_0000, 5_0000 },
            [big["fechas"]] = new[] { T(10, 0, 0), T(9, 0, 0) }, [Map.OperationCodeParam] = big.Code
        })));
        Assert.Equal(2, d.Siphoned.Entries.Count);
    }

    [Fact]
    public void Misma_cantidad_y_jugador_con_otra_fecha_se_guardan_las_dos()
    {
        var (d, parser) = Setup();
        parser.ReceiveUdpPayload(Request(EnergyTab));
        parser.ReceiveUdpPayload(Response(new[] { "Wuju", "Wuju" }, new long[] { 10_0000, 10_0000 }, new[] { T(10, 0, 1), T(10, 0, 2) }));
        Assert.Equal(2, d.Siphoned.Entries.Count);
    }

    [Fact]
    public void Sin_peticion_previa_o_con_listas_desparejas_no_guarda_nada()
    {
        var (d, parser) = Setup();
        parser.ReceiveUdpPayload(Response(new[] { "Wuju" }, new long[] { 10_0000 }, new[] { T(10, 0, 0) }));
        parser.ReceiveUdpPayload(Request(EnergyTab));
        parser.ReceiveUdpPayload(Response(new[] { "Wuju", "Bruno" }, new long[] { 10_0000 }, new[] { T(10, 0, 0) }));
        Assert.Empty(d.Siphoned.Entries);
    }

    [Fact]
    public void Archivo_con_el_formato_que_carga_el_bot_y_sin_duplicar_al_reiniciar()
    {
        var (d, parser) = Setup();
        var dir = Path.Combine(Path.GetTempPath(), "smogg-siph-" + Guid.NewGuid());
        try
        {
            parser.ReceiveUdpPayload(Request(EnergyTab));
            parser.ReceiveUdpPayload(Response(new[] { "Wuju", "Bruno" }, new long[] { 250_0000, -40_0000 }, new[] { T(11, 0, 0) + 1234, T(8, 5, 9) }));

            var folder = new SmoggFolder(dir);
            var written = new SmoggExporter(d, folder, _ => { }).Flush();
            Assert.Contains("EnergiaSifonada.txt", written);
            Assert.DoesNotContain("EnergiaSifonada.txt", new SmoggExporter(d, folder, _ => { }).Flush());

            var text = File.ReadAllText(Path.Combine(dir, "EnergiaSifonada.txt"));
            Assert.Equal(
                "\"Date\"\t\"Player\"\t\"Reason\"\t\"Amount\"\t\"Guild\"\n" +       // sin la lista de guild, Guild vacía
                "\"2026-12-12 08:05:09\"\t\"Bruno\"\t\"Withdrawal\"\t\"-40\"\t\"\"\n" +
                "\"2026-12-12 11:00:00\"\t\"Wuju\"\t\"Deposit\"\t\"250\"\t\"\"\n", text);

            // reinicio: lee el archivo y la misma página no suma nada ni reescribe
            var (d2, parser2) = Setup();
            folder.LoadSiphoned(d2.Siphoned, _ => { });
            Assert.Equal(2, d2.Siphoned.Entries.Count);
            parser2.ReceiveUdpPayload(Request(EnergyTab));
            parser2.ReceiveUdpPayload(Response(new[] { "Wuju", "Bruno" }, new long[] { 250_0000, -40_0000 }, new[] { T(11, 0, 0) + 1234, T(8, 5, 9) }));
            Assert.False(d2.Siphoned.Changed);
            Assert.Equal(2, d2.Siphoned.Entries.Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void La_misma_fila_en_Smogg_y_en_Smogged_son_dos_movimientos_y_el_archivo_guarda_la_guild()
    {
        var t = new SiphonedTracker(2);
        t.OnRequest(2);
        var when = new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc).Ticks;
        Assert.Equal(1, t.OnLogs(new[] { "Daitza" }, new[] { 50_0000L }, new[] { when }, "Smogg"));
        Assert.Equal(0, t.OnLogs(new[] { "Daitza" }, new[] { 50_0000L }, new[] { when }, "Smogg"));
        Assert.Equal(1, t.OnLogs(new[] { "Daitza" }, new[] { 50_0000L }, new[] { when }, "Smogged"));

        var text = AlbionRecolector.Export.SmoggFolder.ToText(t.Snapshot());
        Assert.StartsWith("\"Date\"\t\"Player\"\t\"Reason\"\t\"Amount\"\t\"Guild\"", text);
        var back = AlbionRecolector.Export.SmoggFolder.ParseText(text);
        Assert.Equal(new[] { "Smogg", "Smogged" }, back.Select(e => e.Guild).OrderBy(g => g));
        // un archivo de antes (sin la columna Guild) se sigue leyendo
        Assert.Equal("", AlbionRecolector.Export.SmoggFolder.ParseText("\"Date\"\t\"Player\"\t\"Reason\"\t\"Amount\"\n\"2026-12-18 03:00:00\"\t\"X\"\t\"Deposit\"\t\"5\"\n").Single().Guild);
    }
}
