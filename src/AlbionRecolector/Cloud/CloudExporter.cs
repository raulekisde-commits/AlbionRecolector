using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AlbionRecolector.Albion;
using AlbionRecolector.Export;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Manda a la web Smogg (por internet) lo mismo que SmoggExporter guarda en la carpeta, pero solo lo que cambió desde el último envío
/// que la web aceptó. Dos niveles:
///  PÚBLICOS (los manda toda instalación, sin clave personal; la web los junta de todas):
///  - party:   completa (son pocos bytes), solo si cambió y como mucho cada 5 s.
///  - est:     solo los estimados nuevos o con otro valor, en lotes de 1500 ítems (~100 KB), como mucho cada 30 s.
///             La primera vez se manda todo (~440 KB en 4-5 lotes); después casi nada.
///  RESTRINGIDOS (solo con clave personal, creada por staff en la web):
///  - vaults:  pestañas del banco / cofre: solo las nuevas o actualizadas, como mucho cada 10 s.
/// Si falla (sin internet, la web ocupada, límite de envíos) no se pierde nada: lo pendiente se vuelve a calcular y se reintenta
/// con espera creciente (5 s, 10 s, 20 s… hasta 5 min). Si la web rechaza la clave personal, se dejan de mandar las pestañas
/// (lo público sigue); si rechaza el envío público, se deja de mandar. Siempre se avisa una vez.
/// </summary>
public sealed class CloudExporter
{
    public const int EstimateChunk = 1500;
    public static readonly TimeSpan PartyEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan VaultsEvery = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan EstimatesEvery = TimeSpan.FromSeconds(30);
    /// <summary>La web acepta como mucho 30 envíos por minuto por clave: un lote cada 2 s.</summary>
    public static readonly TimeSpan BetweenBatches = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly AlbionDispatcher _d;
    private readonly ICloudSink _sink;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly Dictionary<string, Dictionary<int, Estimate>> _sentEst = new();
    private readonly Dictionary<Guid, (DateTime LastUpdate, long? Silver)> _sentTabs = new();
    private string? _sentParty;
    private readonly Dictionary<string, DateTime> _lastSent = new();
    private int _failures;
    private DateTime _nextTry = DateTime.MinValue;

    public CloudExporter(AlbionDispatcher dispatcher, ICloudSink sink, Action<string> log,
        Func<DateTime>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _d = dispatcher;
        _sink = sink;
        _log = log;
        _clock = clock ?? (() => DateTime.UtcNow);
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    /// <summary>true si se dejó de mandar todo (el envío público fue rechazado): no se manda más hasta volver a abrir el programa.</summary>
    public bool Disabled { get; private set; }

    /// <summary>true si la clave personal fue rechazada (revocada): se siguen mandando los datos públicos, pero no las pestañas.</summary>
    public bool VaultsDisabled { get; private set; }

    /// <summary>Con false no se manda nada público (party y estimados): solo las pestañas, si hay clave.</summary>
    public bool SendPublic { get; init; } = true;

    private sealed record Batch(string Kind, JsonNode Payload, string What, Action Commit);

    /// <summary>Manda lo pendiente. Devuelve cuántos lotes aceptó la web.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        var now = _clock();
        if (Disabled || now < _nextTry) return 0;

        var batches = Collect(now);
        var sent = 0;
        foreach (var b in batches)
        {
            if (sent > 0) await _delay(BetweenBatches, ct);
            var r = await _sink.PushAsync(b.Kind, b.Payload, ct);
            switch (r)
            {
                case PushResult.Ok:
                    b.Commit();
                    _lastSent[b.Kind] = _clock();
                    sent++;
                    if (_failures > 0) _log("Se recuperó la conexión con la web Smogg.");
                    _failures = 0;
                    break;
                case PushResult.Fatal when b.Kind == "vaults":
                    VaultsDisabled = true;
                    _log($"La web Smogg rechazó tu clave personal ({_sink.LastError}): no se mandan más pestañas del banco. Pedí otra a staff y abrí el programa con --nube. La party y los estimados siguen.");
                    break;
                case PushResult.Fatal:
                    Disabled = true;
                    _log($"La web Smogg rechazó este envío ({_sink.LastError}). Se deja de mandar. Pedí el enlace actual en la web (Cargar logs → Recolector en la nube) y abrí el programa con --nube.");
                    return sent;
                default:
                    _failures++;
                    var wait = r == PushResult.Rejected
                        ? TimeSpan.FromMinutes(5)
                        : TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(_failures - 1, 6))));
                    _nextTry = _clock() + wait;
                    _log($"No se pudo mandar {b.What} a la web ({_sink.LastError}). Reintento en {(int)wait.TotalSeconds} s; no se pierde nada.");
                    return sent;
            }
        }
        return sent;
    }

    private bool Due(string kind, TimeSpan every, DateTime now) =>
        !_lastSent.TryGetValue(kind, out var last) || now - last >= every;

    private List<Batch> Collect(DateTime now)
    {
        var batches = new List<Batch>();
        List<(string Name, int Q, Estimate E)>? est = null;
        JsonNode? vaultsPayload = null;
        List<(Guid Guid, (DateTime, long?) State)>? tabStates = null;
        JsonNode? partyPayload = null;
        string? partyKey = null;

        lock (_d.Sync)
        {
            if (SendPublic && Due("party", PartyEvery, now))
            {
                var players = _d.Party.Snapshot();
                if (players.Count > 0)
                {
                    var node = JsonSerializer.SerializeToNode(SmoggFolder.ToDto(players, _d.Party.LastChangeUtc), Json)!;
                    var key = node.ToJsonString();
                    if (key != _sentParty) { partyPayload = node; partyKey = key; }
                }
            }

            if (_sink.CanSendVaults && !VaultsDisabled && Due("vaults", VaultsEvery, now))
            {
                _d.Vaults.ResolvePending(now);
                var changed = new List<Vault>();
                var states = new List<(Guid, (DateTime, long?))>();
                foreach (var v in _d.Vaults.Vaults)
                {
                    var tabs = v.Tabs.Where(t => t.LastUpdate != DateTime.MinValue
                        && (!_sentTabs.TryGetValue(t.Guid, out var s) || s.LastUpdate != t.LastUpdate || s.Silver != t.EstimatedSilver)).ToList();
                    if (tabs.Count == 0) continue;
                    var copy = new Vault { ClusterIndex = v.ClusterIndex, Location = v.Location, MapType = v.MapType };
                    copy.Tabs.AddRange(tabs);
                    changed.Add(copy);
                    states.AddRange(tabs.Select(t => (t.Guid, (t.LastUpdate, t.EstimatedSilver))));
                }
                if (changed.Count > 0)
                {
                    vaultsPayload = new JsonObject { ["vaults"] = JsonSerializer.SerializeToNode(SmoggFolder.ToDto(changed), Json) };
                    tabStates = states;
                }
            }

            if (SendPublic && Due("est", EstimatesEvery, now))
            {
                est = new();
                foreach (var (name, byQ) in _d.Items.Estimates)
                {
                    foreach (var (q, e) in byQ)
                    {
                        if (!_sentEst.TryGetValue(name, out var sq) || !sq.TryGetValue(q, out var old) || old != e) est.Add((name, q, e));
                    }
                }
            }
        }

        if (partyPayload != null) batches.Add(new Batch("party", partyPayload, "la party", () => _sentParty = partyKey));

        if (vaultsPayload != null && tabStates != null)
        {
            var st = tabStates;
            batches.Add(new Batch("vaults", vaultsPayload, $"{st.Count} pestañas", () => { foreach (var (g, s) in st) _sentTabs[g] = s; }));
        }

        if (est is { Count: > 0 })
        {
            // por nombre, para que un ítem no quede partido entre dos lotes
            var byName = est.GroupBy(x => x.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            for (int i = 0; i < byName.Count; i += EstimateChunk)
            {
                var chunk = byName.Skip(i).Take(EstimateChunk).ToList();
                var items = new JsonObject();
                foreach (var g in chunk)
                {
                    var o = new JsonObject();
                    foreach (var x in g) o[x.Q.ToString()] = new JsonArray(x.E.SeenUtc.Ticks, x.E.ValueInternal);
                    items[g.Key] = o;
                }
                var entries = chunk.SelectMany(g => g).ToList();
                batches.Add(new Batch("est", new JsonObject { ["items"] = items }, $"{chunk.Count} estimados", () =>
                {
                    foreach (var x in entries)
                    {
                        if (!_sentEst.TryGetValue(x.Name, out var sq)) _sentEst[x.Name] = sq = new();
                        sq[x.Q] = x.E;
                    }
                }));
            }
        }
        return batches;
    }
}
