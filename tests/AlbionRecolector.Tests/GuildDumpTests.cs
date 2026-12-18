using AlbionRecolector.Albion;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

public class GuildDumpTests
{
    private const string MapJson = """
        {
          "puertos_udp": [5056],
          "parametro_codigo_evento": 252,
          "parametro_codigo_operacion": 253,
          "eventos": { "NewCharacter": { "codigo": 29, "params": { "nombre": 1 } } },
          "operaciones": {},
          "volcado_guild": { "eventos": [106], "operaciones": [309], "lista_textos_minima": 3 }
        }
        """;

    private static readonly ProtocolMap Map = ProtocolMap.Parse(MapJson);

    private static PhotonMessage Ev(short code, params (byte k, object? v)[] ps)
    {
        var p = ps.ToDictionary(x => x.k, x => x.v);
        p[252] = code;
        return new PhotonMessage(PhotonMessageKind.Event, 1, 0, p);
    }

    private static (GuildDump dump, List<string> lines) New()
    {
        var lines = new List<string>();
        return (new GuildDump(Map, lines.Add, () => new DateTime(2026, 12, 18, 10, 0, 0)), lines);
    }

    [Fact]
    public void Lee_la_seccion_volcado_guild()
    {
        Assert.Contains((short)106, Map.DumpEventCodes);
        Assert.Contains((short)309, Map.DumpOperationCodes);
        Assert.Equal(3, Map.DumpMinTextList);
        Assert.Empty(ProtocolMap.Parse("""{ "puertos_udp": [1], "parametro_codigo_evento": 252, "parametro_codigo_operacion": 253 }""").DumpEventCodes);
    }

    [Fact]
    public void Vuelca_los_candidatos_y_las_listas_largas_e_ignora_lo_demas()
    {
        var (dump, lines) = New();
        dump.OnMessage(Ev(3, (0, 1L), (1, new[] { 1.5f, 2f })));                           // movimiento: no
        dump.OnMessage(Ev(106, (0, 42), (1, true)));                                    // candidato
        dump.OnMessage(Ev(500, (1, new[] { "Daitza", "NicoVian", "WujuuDeLaRua" }),
                               (2, new[] { "Online", "Online", "12/18/2026" })));       // lista larga con código desconocido
        Assert.Equal(2, dump.Count);
        Assert.Contains("Evento 106 [candidato]", lines[0]);
        Assert.Contains("1 = true", lines[0]);
        Assert.DoesNotContain("252 =", lines[0]);
        Assert.Contains("Evento 500 [lista larga]", lines[1]);
        Assert.Contains("\"NicoVian\"", lines[1]);
        Assert.Equal(5, dump.KnownNames);   // nombres y textos distintos de las listas largas
    }

    [Fact]
    public void Despues_de_la_lista_vuelca_los_avisos_que_nombran_a_un_miembro()
    {
        var (dump, lines) = New();
        var g = Guid.NewGuid();
        dump.OnMessage(Ev(500, (1, new[] { "Daitza", "NicoVian", "Fenixyz" }), (2, g.ToByteArray())));
        dump.OnMessage(Ev(777, (1, "NicoVian"), (2, false)));     // aviso suelto con un nombre conocido
        dump.OnMessage(Ev(778, (5, g.ToByteArray())));            // aviso con el GUID de la lista
        dump.OnMessage(Ev(29, (1, "NicoVian")));                  // NewCharacter ya lo lee el recolector: no
        dump.OnMessage(Ev(779, (1, "Desconocido")));              // nadie de la guild: no
        Assert.Equal(3, dump.Count);
        Assert.Contains("[menciona a un miembro]", lines[1]);
        Assert.Contains("guid " + g, lines[2]);
    }
}
