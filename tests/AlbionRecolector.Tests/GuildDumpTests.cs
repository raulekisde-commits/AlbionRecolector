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
          "volcado_guild": { "eventos": [104, 106], "operaciones": [309], "lista_textos_minima": 3, "aprender_de": [104], "primeras_operaciones": 2 }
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

    [Fact]
    public void Aprende_de_los_avisos_de_miembro_y_busca_dentro_de_diccionarios()
    {
        var (dump, lines) = New();
        var g = Guid.NewGuid();
        dump.OnMessage(Ev(104, (0, g.ToByteArray()), (1, "MikazukiArg"), (2, true)));
        dump.OnMessage(Ev(900, (3, new Dictionary<object, object?> { [1] = new object[] { "MikazukiArg", 5 } })));
        dump.OnMessage(Ev(901, (3, new Dictionary<object, object?> { [1] = "Otro" })));
        Assert.Equal(2, dump.Count);
        Assert.Contains("Evento 900 [menciona a un miembro]", lines[1]);
    }

    [Fact]
    public void Una_lista_de_diccionarios_con_nombres_cuenta_como_lista_larga()
    {
        var (dump, lines) = New();
        var rows = new[] { "A", "B", "C" }.Select(n => new Dictionary<object, object?> { ["n"] = n }).ToArray();
        dump.OnMessage(Ev(902, (1, rows)));
        Assert.Contains("Evento 902 [lista larga]", Assert.Single(lines));
    }

    [Fact]
    public void Vuelca_las_primeras_veces_de_cada_pedido_y_respuesta_desconocidos()
    {
        var (dump, lines) = New();
        PhotonMessage Op(PhotonMessageKind k, short code) => new(k, 1, 0, new Dictionary<byte, object?> { [253] = code, [0] = 7 });
        for (int i = 0; i < 5; i++) dump.OnMessage(Op(PhotonMessageKind.Request, 21));
        dump.OnMessage(Op(PhotonMessageKind.Response, 21));
        dump.OnMessage(Op(PhotonMessageKind.Event, 21));
        Assert.Equal(3, dump.Count);
        Assert.Contains("Pedido 21 [operación 1/2]", lines[0]);
        Assert.Contains("Respuesta 21 [operación 1/2]", lines[2]);
    }
}
