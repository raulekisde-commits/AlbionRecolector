using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AlbionRecolector.Albion;
using AlbionRecolector.Export;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Manda a la web Smogg (por internet) lo mismo que SmoggExporter guarda en la carpeta, pero solo lo que la web todavía no tiene.
/// Dos niveles:
///  PÚBLICOS (los manda toda instalación, sin clave personal; la web los junta de todas):
///  - party:   completa (son pocos bytes), solo si cambió, como mucho cada 5 s y solo con un CTA en curso (PartyWhen).
///  - est:     solo los estimados nuevos o con otro valor (o con el mismo valor pero visto hace más de 6 h, para refrescar
///             la fecha), en lotes de 1500 ítems (~100 KB), como mucho cada 30 s.
///  RESTRINGIDOS (solo con clave personal, creada por staff en la web):
///  - vaults:  pestañas del banco / cofre con contenido nuevo, en lotes de hasta 20 pestañas y ~300 KB (la web corta en 600 KB
///             por envío y junta pestaña por pestaña, así que partir no pierde nada). Si se vuelve a abrir una pestaña igual,
///             no se manda de nuevo (salvo que haga más de 1 h, para refrescar la fecha). Como mucho cada 10 s.
///             Solo se mandan enteras las pestañas agregadas en la web (recolector_track, migración v44); de las demás va una vez el
///             nombre, el lugar y si es personal, sin los ítems. Si no se pudo saber cuáles se siguen, va todo y la web descarta.
///  - embo:    filas del log de energía sifonada (con guild, de los últimos EmboMaxAge) que la web no recibió, y los tramos del log
///             vistos enteros (SiphonedTracker.PendingWindows). Lotes de EmboRowsChunk filas; los tramos van en el último. Cada 10 s.
///             Va a recolector_embo_push (migración v42); el bot las carga al balance y pide en el encargo solo lo que falta.
/// Lo que la web aceptó queda anotado en los lectores (VaultTab.SentContent, ItemTracker.MarkSent): SmoggExporter lo usa para
/// borrar del disco las pestañas ya enviadas y para recordar los estimados enviados al volver a abrir el programa.
/// Si falla (sin internet, la web ocupada, límite de envíos) no se pierde nada: lo pendiente se vuelve a calcular y se reintenta
/// con espera creciente (5 s, 10 s, 20 s… hasta 5 min), por separado para cada tipo (si fallan las pestañas, la party y los
/// estimados siguen). El mismo error se avisa una vez; los repetidos solo con --detalle. Si la web rechaza la clave personal,
/// se dejan de mandar las pestañas (lo público sigue); si rechaza el envío público, se deja de mandar.
/// </summary>
public sealed class CloudExporter
{
    public const int EstimateChunk = 1500;
    /// <summary>Bytes de estimados por envío como mucho (la web corta en 300 KB contando los espacios que agrega).</summary>
    public const int EstimateBytesChunk = 200_000;
    /// <summary>Pestañas por envío como mucho (la web acepta 50 lugares y 600 KB por envío).</summary>
    public const int VaultTabsChunk = 20;
    /// <summary>Bytes de pestañas por envío como mucho (la mitad del límite de la web, para tener margen).</summary>
    public const int VaultBytesChunk = 300_000;
    public static readonly TimeSpan PartyEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan VaultsEvery = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan EmboEvery = TimeSpan.FromSeconds(10);
    /// <summary>Filas de energía por envío (~70 bytes cada una; la web corta en 3000 filas y 400 KB).</summary>
    public const int EmboRowsChunk = 2000;
    /// <summary>Filas más viejas que esto no se mandan: el bot mira los últimos 10 días.</summary>
    public static readonly TimeSpan EmboMaxAge = TimeSpan.FromDays(9);
    public static readonly TimeSpan EstimatesEvery = TimeSpan.FromSeconds(30);
    /// <summary>Una pestaña igual a la ya enviada se vuelve a mandar recién pasado este tiempo (solo para refrescar la fecha).</summary>
    public static readonly TimeSpan VaultRefresh = TimeSpan.FromHours(1);
    /// <summary>Un estimado con el mismo valor se vuelve a mandar recién pasado este tiempo (solo para refrescar la fecha).</summary>
    public static readonly TimeSpan EstimateRefresh = TimeSpan.FromHours(6);
    /// <summary>Cada cuánto se vuelve a preguntar qué pestañas se siguen, aunque no se haya abierto ninguna.</summary>
    public static readonly TimeSpan TrackEvery = TimeSpan.FromMinutes(10);
    /// <summary>La web acepta como mucho 30 envíos por minuto por clave: un lote cada 2 s.</summary>
    public static readonly TimeSpan BetweenBatches = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly AlbionDispatcher _d;
    private readonly ICloudSink _sink;
    private readonly Action<string> _log;
    private readonly Action<string> _detail;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private string? _sentParty;
    private IReadOnlySet<string>? _tracked;
    private DateTime _trackedAt = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _lastSent = new();
    private readonly Dictionary<string, int> _failures = new();
    private readonly Dictionary<string, DateTime> _nextTry = new();
    private readonly Dictionary<string, string> _lastError = new();

    public CloudExporter(AlbionDispatcher dispatcher, ICloudSink sink, Action<string> log,
        Func<DateTime>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? detail = null)
    {
        _d = dispatcher;
        _sink = sink;
        _log = log;
        _detail = detail ?? (_ => { });
        _clock = clock ?? (() => DateTime.UtcNow);
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    /// <summary>true si se dejó de mandar todo (el envío público fue rechazado): no se manda más hasta volver a abrir el programa.</summary>
    public bool Disabled { get; private set; }

    /// <summary>true si la clave personal fue rechazada (revocada): se siguen mandando los datos públicos, pero no las pestañas.</summary>
    public bool VaultsDisabled { get; private set; }

    /// <summary>Con false no se manda nada público (party y estimados): solo las pestañas, si hay clave.</summary>
    public bool SendPublic { get; init; } = true;

    /// <summary>Si está puesto, la party se manda solo cuando devuelve true (Program: solo con un CTA en curso,
    /// CtaSync.Running). Sin poner, se manda siempre que cambie.</summary>
    public Func<bool>? PartyWhen { get; init; }

    /// <summary>Qué aceptó la web en el último FlushAsync (para el resumen de la consola).</summary>
    public sealed record Summary(bool Party, int Tabs, int Estimates, int Embo = 0)
    {
        public bool Any => Party || Tabs > 0 || Estimates > 0 || Embo > 0;

        public override string ToString() => Describe(withEstimates: true);

        /// <summary>Sin los estimados: van en segundo plano y la consola no los repite en cada envío.</summary>
        public string Describe(bool withEstimates) => string.Join(", ", new[]
        {
            Party ? "la party" : null,
            Tabs > 0 ? $"{Tabs} pestaña{(Tabs == 1 ? "" : "s")}" : null,
            Embo > 0 ? $"{Embo} fila{(Embo == 1 ? "" : "s")} de energía sifonada" : null,
            withEstimates && Estimates > 0 ? $"{Estimates} estimado{(Estimates == 1 ? "" : "s")}" : null
        }.Where(x => x != null));
    }

    public Summary LastSummary { get; private set; } = new(false, 0, 0);

    private sealed record Batch(string Kind, JsonNode Payload, string What, int Count, Action Commit);

    /// <summary>Manda lo pendiente. Devuelve cuántos lotes aceptó la web.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        var now = _clock();
        LastSummary = new(false, 0, 0);
        if (Disabled) return 0;

        await RefreshTrackedAsync(now, ct);
        var batches = Collect(now);
        var sent = 0;
        var failedKinds = new HashSet<string>();
        bool party = false; int tabs = 0, est = 0, embo = 0;
        try
        {
            foreach (var b in batches)
            {
                if (failedKinds.Contains(b.Kind) || (b.Kind is "vaults" or "embo" && VaultsDisabled)) continue;
                if (sent > 0) await _delay(BetweenBatches, ct);
                var r = await _sink.PushAsync(b.Kind, b.Payload, ct);
                switch (r)
                {
                    case PushResult.Ok:
                        lock (_d.Sync) b.Commit();
                        _lastSent[b.Kind] = _clock();
                        sent++;
                        if (b.Kind == "party") party = true;
                        else if (b.Kind == "vaults") tabs += b.Count;
                        else if (b.Kind == "embo") embo += b.Count;
                        else est += b.Count;
                        if (_failures.GetValueOrDefault(b.Kind) > 0 && _lastError.ContainsKey(b.Kind)) Say(b.Kind, "Se recuperó la conexión con la web Smogg.");
                        _failures[b.Kind] = 0;
                        _lastError.Remove(b.Kind);
                        break;
                    case PushResult.Fatal when b.Kind is "vaults" or "embo":
                        VaultsDisabled = true;
                        _log($"La web Smogg rechazó tu clave personal ({_sink.LastError}): no se mandan más pestañas del banco ni la energía sifonada. Pedí otra a staff y abrí el programa con --nube. La party y los estimados siguen.");
                        break;
                    case PushResult.Fatal:
                        Disabled = true;
                        _log($"La web Smogg rechazó este envío ({_sink.LastError}). Se deja de mandar. Pedí el enlace actual en la web (Pestañas y recolector → Recolector en la nube) y abrí el programa con --nube.");
                        return sent;
                    default:
                        failedKinds.Add(b.Kind);
                        var n = _failures[b.Kind] = _failures.GetValueOrDefault(b.Kind) + 1;
                        var wait = r == PushResult.Rejected
                            ? TimeSpan.FromMinutes(5)
                            : TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(n - 1, 6))));
                        _nextTry[b.Kind] = _clock() + wait;
                        var msg = $"No se pudo mandar {b.What} a la web ({_sink.LastError}). Reintento en {(int)wait.TotalSeconds} s; no se pierde nada.";
                        // el mismo error una sola vez; los repetidos, solo con --detalle
                        if (_lastError.TryGetValue(b.Kind, out var prev) && prev == _sink.LastError) _detail(msg);
                        else Say(b.Kind, msg);
                        _lastError[b.Kind] = _sink.LastError;
                        break;
                }
            }
        }
        finally
        {
            LastSummary = new(party, tabs, est, embo);
        }
        return sent;
    }

    private static string TrackKey(Vault v, VaultTab t) => v.ClusterIndex + "|" + t.Guid.ToString("D");

    /// <summary>Pregunta qué pestañas se siguen antes de mandar una recién abierta, y cada TrackEvery por si agregaron otra.</summary>
    private async Task RefreshTrackedAsync(DateTime now, CancellationToken ct)
    {
        if (!_sink.CanSendVaults || VaultsDisabled || !Due("vaults", VaultsEvery, now)) return;
        bool ask;
        lock (_d.Sync)
        {
            var seen = _d.Vaults.Vaults.SelectMany(v => v.Tabs).Where(t => t.LastUpdate != DateTime.MinValue).ToList();
            ask = seen.Count > 0 && (now - _trackedAt >= TrackEvery || (now - _trackedAt >= VaultsEvery && seen.Any(t => t.LastUpdate >= _trackedAt)));
        }
        if (!ask) return;
        var tracked = await _sink.TrackedAsync(ct);
        _trackedAt = now;
        if (tracked != null) _tracked = tracked;   // si falló, vale la lista anterior
    }

    /// <summary>
    /// Los estimados se mandan solos todo el tiempo: su primer aviso (error o recuperación) se muestra y los siguientes
    /// quedan solo con --detalle, para no llenar la consola. Las pestañas y la party se avisan siempre.
    /// </summary>
    private void Say(string kind, string msg)
    {
        if (kind == "est" && !_estWarned.Add(msg.StartsWith("Se recuperó", StringComparison.Ordinal) ? "ok" : "error")) _detail(msg);
        else _log(msg);
    }

    private readonly HashSet<string> _estWarned = new();

    private bool Due(string kind, TimeSpan every, DateTime now) =>
        (!_nextTry.TryGetValue(kind, out var next) || now >= next)
        && (!_lastSent.TryGetValue(kind, out var last) || now - last >= every);

    private List<Batch> Collect(DateTime now)
    {
        var batches = new List<Batch>();
        List<(string Name, int Q, Estimate E)>? est = null;
        List<(Vault Vault, VaultTab Tab, int Key, int Bytes)>? tabs = null;
        JsonNode? partyPayload = null;
        IReadOnlyList<SiphonedEntry>? emboRows = null;
        IReadOnlyList<SiphonedWindow>? emboWindows = null;
        string? partyKey = null;

        lock (_d.Sync)
        {
            if (SendPublic && (PartyWhen == null || PartyWhen()) && !_d.Party.Uncertain && Due("party", PartyEvery, now))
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
                tabs = new();
                foreach (var v in _d.Vaults.Vaults)
                {
                    foreach (var t in v.Tabs)
                    {
                        t.HeadOnly = _tracked != null && !_tracked.Contains(TrackKey(v, t));
                        if (!NeedsSend(v, t, now, out var key)) continue;
                        var one = v.CopyWithoutTabs();
                        one.Tabs.Add(t);
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(ToPayload(new[] { one }), Json).Length;
                        tabs.Add((v, t, key, bytes));
                    }
                }
            }

            if (_sink.CanSendVaults && !VaultsDisabled && Due("embo", EmboEvery, now))
            {
                emboRows = _d.Siphoned.PendingRows(now, EmboMaxAge);
                emboWindows = _d.Siphoned.PendingWindows();
            }

            if (SendPublic && !_d.LooksOutdated && Due("est", EstimatesEvery, now))
            {
                est = new();
                foreach (var (name, byQ) in _d.Items.Estimates)
                {
                    foreach (var (q, e) in byQ)
                    {
                        var old = _d.Items.SentEstimate(name, q);
                        if (old is not Estimate o || o.ValueInternal != e.ValueInternal || e.SeenUtc - o.SeenUtc >= EstimateRefresh) est.Add((name, q, e));
                    }
                }
            }
        }

        if (partyPayload != null) batches.Add(new Batch("party", partyPayload, "la party", 0, () => _sentParty = partyKey));

        if (tabs is { Count: > 0 })
        {
            // lotes chicos: hasta VaultTabsChunk pestañas y VaultBytesChunk bytes (una pestaña sola siempre entra: máx. 1000 casilleros)
            var group = new List<(Vault Vault, VaultTab Tab, int Key, int Bytes)>();
            int size = 0;
            void Close()
            {
                if (group.Count == 0) return;
                var part = group.ToList();
                var vaults = part.GroupBy(x => x.Vault).Select(g =>
                {
                    var copy = g.Key.CopyWithoutTabs();
                    copy.Tabs.AddRange(g.Select(x => x.Tab));
                    return copy;
                }).ToList();
                var payload = new JsonObject { ["vaults"] = JsonSerializer.SerializeToNode(ToPayload(vaults), Json) };
                // se anota lo que se mandó (no lo que haya ahora: si la pestaña cambió mientras tanto, se vuelve a mandar)
                var marks = part.Select(x => (x.Tab, x.Key, x.Tab.LastUpdate, x.Tab.HeadOnly)).ToList();
                var full = marks.Count(m => !m.HeadOnly);   // en la consola se cuentan solo las que van con ítems
                batches.Add(new Batch("vaults", payload, $"{part.Count} pestaña{(part.Count == 1 ? "" : "s")}", full, () =>
                {
                    foreach (var (t, key, upd, head) in marks)
                    {
                        // si después la agregan en la web, tiene que ir entera aunque no haya cambiado
                        if (head) { t.SentHead = key; t.SentContent = null; }
                        else { t.SentContent = key; t.SentUpdate = upd; t.SentHead = null; }
                    }
                    _d.Vaults.Changed = true; // para que SmoggExporter las saque del disco
                }));
                group.Clear();
                size = 0;
            }
            foreach (var x in tabs)
            {
                if (group.Count >= VaultTabsChunk || (group.Count > 0 && size + x.Bytes > VaultBytesChunk)) Close();
                group.Add(x);
                size += x.Bytes;
            }
            Close();
        }

        if (emboRows is { Count: > 0 } || emboWindows is { Count: > 0 })
        {
            var rows = emboRows ?? Array.Empty<SiphonedEntry>();
            var wins = emboWindows ?? Array.Empty<SiphonedWindow>();
            static string T(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            for (int i = 0; i == 0 || i < rows.Count; i += EmboRowsChunk)
            {
                var part = rows.Skip(i).Take(EmboRowsChunk).ToList();
                var last = i + EmboRowsChunk >= rows.Count;
                var partWins = last ? wins.ToList() : new List<SiphonedWindow>();
                var payload = new JsonObject
                {
                    ["rows"] = new JsonArray(part.Select(e => (JsonNode)new JsonObject
                    {
                        ["g"] = e.Guild, ["t"] = T(e.WhenUtc), ["p"] = e.Player, ["a"] = e.Amount
                    }).ToArray()),
                    ["windows"] = new JsonArray(partWins.Select(w => (JsonNode)new JsonObject
                    {
                        ["g"] = w.Guild, ["f"] = T(w.FromUtc), ["t"] = T(w.ToUtc)
                    }).ToArray())
                };
                batches.Add(new Batch("embo", payload, $"{part.Count} filas de energía sifonada", part.Count, () =>
                {
                    _d.Siphoned.MarkSent(part);
                    _d.Siphoned.MarkWindowsSent(partWins);
                }));
            }
        }

        if (est is { Count: > 0 })
        {
            // por nombre, para que un ítem no quede partido entre dos lotes
            var byName = est.GroupBy(x => x.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            for (int i = 0; i < byName.Count;)
            {
                var chunk = byName.GetRange(i, 0);
                for (int size = 0; i < byName.Count && chunk.Count < EstimateChunk; i++)
                {
                    // ,"NOMBRE": {"-1": [638000000000000000, 123456789012]}
                    int bytes = byName[i].Key.Length + 8 + byName[i].Count() * 48;
                    if (chunk.Count > 0 && size + bytes > EstimateBytesChunk) break;
                    size += bytes;
                    chunk.Add(byName[i]);
                }
                var items = new JsonObject();
                foreach (var g in chunk)
                {
                    var o = new JsonObject();
                    foreach (var x in g) o[x.Q.ToString()] = new JsonArray(x.E.SeenUtc.Ticks, x.E.ValueInternal);
                    items[g.Key] = o;
                }
                var entries = chunk.SelectMany(g => g).ToList();
                batches.Add(new Batch("est", new JsonObject { ["items"] = items }, $"{chunk.Count} estimados", chunk.Count, () =>
                {
                    foreach (var x in entries) _d.Items.MarkSent(x.Name, x.Q, x.E);
                    _d.Items.EstimatesChanged = true; // para que SmoggExporter guarde qué ya tiene la web
                }));
            }
        }
        return batches;
    }

    /// <summary>La pestaña tiene contenido que la web no tiene (o lo tiene, pero con fecha de hace más de VaultRefresh).</summary>
    private static bool NeedsSend(Vault v, VaultTab t, DateTime now, out int key)
    {
        key = 0;
        if (t.LastUpdate == DateTime.MinValue || t.PendingSlots != null) return false;
        if (t.HeadOnly)
        {
            key = HashCode.Combine(t.Name, t.Icon, t.IsGuild, v.Kind, v.MapId, v.Raw);
            return t.SentHead != key;
        }
        key = t.ContentKey();
        if (t.SentContent != key) return true;
        return t.LastUpdate > t.SentUpdate && t.LastUpdate - t.SentUpdate >= VaultRefresh;
    }

    /// <summary>Las pestañas en el formato de la web; las que no se siguen van sin ítems ni valor.</summary>
    private static List<SmoggFolder.VaultDto> ToPayload(IReadOnlyList<Vault> vaults)
    {
        var dto = SmoggFolder.ToDto(vaults);
        for (int i = 0; i < dto.Count; i++)
        {
            for (int j = 0; j < dto[i].VaultContainer.Count; j++)
            {
                if (!vaults[i].Tabs[j].HeadOnly) continue;
                var c = dto[i].VaultContainer[j];
                c.Head = true;
                c.Slots = c.Items.Count;
                c.Items = new();
                c.EstimatedSilver = null;
            }
        }
        return dto;
    }

    /// <summary>true si la web ya tiene esta pestaña tal como está, o no la sigue y ya sabe que existe (SmoggExporter la saca del disco).</summary>
    public static bool AlreadySent(VaultTab t) =>
        (t.HeadOnly && t.SentHead != null && t.PendingSlots == null)
        || t.LastUpdate != DateTime.MinValue && t.PendingSlots == null && t.SentContent == t.ContentKey()
        && (t.LastUpdate <= t.SentUpdate || t.LastUpdate - t.SentUpdate < VaultRefresh);
}
