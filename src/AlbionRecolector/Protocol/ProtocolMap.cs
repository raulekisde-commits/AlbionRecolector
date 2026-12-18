using System.Text.Json;

namespace AlbionRecolector.Protocol;

/// <summary>Un evento u operación de Albion: su código y las claves de sus parámetros (de protocol-map.json).</summary>
public sealed class MessageDef
{
    public MessageDef(string name, short code, IReadOnlyDictionary<string, byte> parameters)
    {
        Name = name;
        Code = code;
        Parameters = parameters;
    }

    public string Name { get; }
    public short Code { get; }
    public IReadOnlyDictionary<string, byte> Parameters { get; }

    /// <summary>Clave del parámetro con ese nombre. Si falta en protocol-map.json es un error de configuración.</summary>
    public byte this[string param] => Parameters.TryGetValue(param, out var key)
        ? key
        : throw new KeyNotFoundException($"protocol-map.json: falta el parámetro \"{param}\" en {Name}");
}

/// <summary>
/// Todo lo que cambia con un parche de Albion vive en protocol-map.json (regla 3 de CLAUDE.md).
/// El código pide los eventos por nombre; nunca usa números sueltos.
/// </summary>
public sealed class ProtocolMap
{
    private readonly Dictionary<string, MessageDef> _events;
    private readonly Dictionary<string, MessageDef> _operations;
    private readonly Dictionary<short, MessageDef> _eventsByCode;
    private readonly Dictionary<short, MessageDef> _operationsByCode;

    private ProtocolMap(
        Dictionary<string, MessageDef> events,
        Dictionary<string, MessageDef> operations,
        IReadOnlyList<int> udpPorts,
        byte eventCodeParam,
        byte operationCodeParam,
        string? syncedWithSa,
        IReadOnlyDictionary<string, int> constants,
        string serverRegion,
        IReadOnlySet<short> dumpEvents,
        IReadOnlySet<short> dumpOperations,
        int dumpMinTextList,
        IReadOnlySet<short> dumpLearnEvents,
        int dumpFirstOperations)
    {
        DumpFirstOperations = dumpFirstOperations;
        DumpLearnEventCodes = dumpLearnEvents;
        DumpEventCodes = dumpEvents;
        DumpOperationCodes = dumpOperations;
        DumpMinTextList = dumpMinTextList;
        _events = events;
        _operations = operations;
        _eventsByCode = events.Values.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.First());
        _operationsByCode = operations.Values.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.First());
        UdpPorts = udpPorts;
        EventCodeParam = eventCodeParam;
        OperationCodeParam = operationCodeParam;
        SyncedWithSa = syncedWithSa;
        Constants = constants;
        ServerRegion = serverRegion;
    }

    /// <summary>Códigos de eventos que se vuelcan con --volcar-guild (sección "volcado_guild").</summary>
    public IReadOnlySet<short> DumpEventCodes { get; }

    /// <summary>Códigos de operaciones (pedido y respuesta) que se vuelcan con --volcar-guild.</summary>
    public IReadOnlySet<short> DumpOperationCodes { get; }

    /// <summary>Eventos de un miembro (nombre + GUID) de los que el volcado aprende a quién buscar.</summary>
    public IReadOnlySet<short> DumpLearnEventCodes { get; }

    /// <summary>Cuántas veces se vuelca cada pedido / respuesta que el recolector no lee (0 = ninguna).</summary>
    public int DumpFirstOperations { get; }

    /// <summary>Desde cuántos textos una lista se considera "larga" (posible lista de miembros) para el volcado.</summary>
    public int DumpMinTextList { get; }

    /// <summary>Servidor de Albion (West, East, Europe). Va en cada línea de loot.</summary>
    public string ServerRegion { get; }

    /// <summary>Valores sueltos que también cambian con los parches (sección "constantes").</summary>
    public IReadOnlyDictionary<string, int> Constants { get; }

    public int Constant(string name) => Constants.TryGetValue(name, out var v)
        ? v
        : throw new KeyNotFoundException($"protocol-map.json: falta la constante \"{name}\"");

    public IReadOnlyList<int> UdpPorts { get; }
    public byte EventCodeParam { get; }
    public byte OperationCodeParam { get; }
    public string? SyncedWithSa { get; }

    public MessageDef Event(string name) => _events.TryGetValue(name, out var d)
        ? d
        : throw new KeyNotFoundException($"protocol-map.json: falta el evento \"{name}\"");

    public MessageDef Operation(string name) => _operations.TryGetValue(name, out var d)
        ? d
        : throw new KeyNotFoundException($"protocol-map.json: falta la operación \"{name}\"");

    public MessageDef? EventByCode(short code) => _eventsByCode.GetValueOrDefault(code);

    public MessageDef? OperationByCode(short code) => _operationsByCode.GetValueOrDefault(code);

    public static ProtocolMap Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>La copia de protocol-map.json que viaja adentro del .exe (se usa si no hay una al lado del programa).</summary>
    public static ProtocolMap LoadEmbedded()
    {
        using var stream = typeof(ProtocolMap).Assembly.GetManifestResourceStream("protocol-map.json")
            ?? throw new InvalidOperationException("El programa no trae protocol-map.json adentro.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static ProtocolMap Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;

        var ports = root.TryGetProperty("puertos_udp", out var p)
            ? p.EnumerateArray().Select(x => x.GetInt32()).ToList()
            : new List<int>();
        if (ports.Count == 0) throw new InvalidDataException("protocol-map.json: falta \"puertos_udp\"");

        string? sa = null;
        if (root.TryGetProperty("synced_with", out var sw) && sw.TryGetProperty("StatisticsAnalysisTool", out var saEl) && saEl.ValueKind == JsonValueKind.String)
        {
            sa = saEl.GetString();
        }

        return new ProtocolMap(
            ReadDefs(root, "eventos"),
            ReadDefs(root, "operaciones"),
            ports,
            (byte)root.GetProperty("parametro_codigo_evento").GetInt32(),
            (byte)root.GetProperty("parametro_codigo_operacion").GetInt32(),
            sa,
            root.TryGetProperty("constantes", out var cs)
                ? cs.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt32())
                : new Dictionary<string, int>(),
            root.TryGetProperty("servidor", out var sv) && sv.TryGetProperty("region", out var rg) && rg.GetString() is { Length: > 0 } region ? region : "West",
            DumpCodes(root, "eventos"),
            DumpCodes(root, "operaciones"),
            root.TryGetProperty("volcado_guild", out var vg) && vg.TryGetProperty("lista_textos_minima", out var mn) ? mn.GetInt32() : 10,
            DumpCodes(root, "aprender_de"),
            root.TryGetProperty("volcado_guild", out var vg2) && vg2.TryGetProperty("primeras_operaciones", out var po) ? po.GetInt32() : 0);
    }

    private static HashSet<short> DumpCodes(JsonElement root, string section) =>
        root.TryGetProperty("volcado_guild", out var vg) && vg.TryGetProperty(section, out var arr)
            ? arr.EnumerateArray().Select(x => (short)x.GetInt32()).ToHashSet()
            : new HashSet<short>();

    private static Dictionary<string, MessageDef> ReadDefs(JsonElement root, string section)
    {
        var result = new Dictionary<string, MessageDef>(StringComparer.Ordinal);
        if (!root.TryGetProperty(section, out var el)) return result;
        foreach (var prop in el.EnumerateObject())
        {
            var code = (short)prop.Value.GetProperty("codigo").GetInt32();
            var pars = new Dictionary<string, byte>(StringComparer.Ordinal);
            if (prop.Value.TryGetProperty("params", out var ps))
            {
                foreach (var pp in ps.EnumerateObject()) pars[pp.Name] = (byte)pp.Value.GetInt32();
            }
            result[prop.Name] = new MessageDef(prop.Name, code, pars);
        }
        return result;
    }

    /// <summary>Busca protocol-map.json al lado del programa y, si no está, subiendo carpetas (para correr desde el repo).</summary>
    public static string? Find()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "protocol-map.json");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}
