using AlbionRecolector.Albion;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Mantiene la web al día durante un CTA: pregunta si hay uno activo (inscripciones, en curso, o terminado hace menos
/// de 2 h), manda la party cuando cambia (solo con el CTA en curso: desde que cierra la inscripción hasta que termina)
/// y el loot cada ~12 minutos, al terminar el CTA y al cerrar el programa.
/// Party, loot y conectados van por separado: si la web rechaza uno, los otros siguen y ese se reintenta con espera creciente.
/// Los lotes son idempotentes: el servidor ignora un número de línea que ya recibió, así que reintentar no duplica.
/// </summary>
public sealed class CtaSync
{
    public static readonly TimeSpan LootEvery = TimeSpan.FromMinutes(12);
    public static readonly TimeSpan AskEvery = TimeSpan.FromMinutes(1);
    /// <summary>La web toma loot hasta 2 h después de terminado el CTA.</summary>
    public static readonly TimeSpan LootGrace = TimeSpan.FromHours(2);
    private const int BatchSize = 500;
    private const int PresenceBatch = 400;
    private static readonly TimeSpan LootMargin = TimeSpan.FromMinutes(10);

    /// <summary>Lo que se muestra cuando cierra la inscripción del CTA (Program lo resalta en la consola).</summary>
    public const string CtaStartedMessage = "Log de CTA activado: arranca el log de party, loot y conectados de la guild.";
    public const string CtaEndedMessage = "CTA terminado: se manda lo último del loot y se cierra el log de CTA.";

    private readonly AlbionDispatcher _d;
    private readonly ISmoggApi _api;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _clock;

    private bool _registered;
    private DateTime _lastAsk = DateTime.MinValue;
    private LootTarget? _current;
    private readonly List<LootTarget> _previous = new();
    private string _lastPhase = ActiveCta.None;
    private DateTime _lastLootPush;
    private bool _finalDone;
    private string? _lastParty;
    private int _presenceUpTo;
    private int _presenceList = -1;
    private string? _presenceGuild;
    private bool _presenceOff;
    private bool _presenceFinal;
    private volatile bool _running;

    private readonly Backoff _web = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
    private readonly Backoff _party = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
    private readonly Backoff _loot = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
    private readonly Backoff _presence = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

    /// <summary>true mientras hay un CTA en curso (inscripción cerrada y sin terminar). Fuera de ese tramo no se manda la
    /// party a la web (ni la del CTA ni la pública de CloudExporter).</summary>
    public bool Running => _running;

    public CtaSync(AlbionDispatcher dispatcher, ISmoggApi api, Action<string> log, Func<DateTime>? clock = null)
    {
        _d = dispatcher;
        _api = api;
        _log = log;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Un CTA y hasta qué línea de loot ya recibió.</summary>
    private sealed class LootTarget
    {
        public required ActiveCta Cta { get; set; }
        public int SentUpTo { get; set; }
        /// <summary>Cuándo dejó de ser el CTA activo (null = es el actual): su loot llega hasta ahí.</summary>
        public DateTime? LeftUtc { get; set; }
        public bool Full { get; set; }
        public Backoff Retry { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
        public bool Is(ActiveCta c) => Cta.GuildId == c.GuildId && Cta.RunId == c.RunId;
    }

    /// <summary>Espera creciente entre reintentos; el mismo error se avisa una sola vez.</summary>
    private sealed class Backoff
    {
        private readonly TimeSpan _first, _max;
        private int _failures;
        private DateTime _next = DateTime.MinValue;
        private string? _said;

        public Backoff(TimeSpan first, TimeSpan max) { _first = first; _max = max; }

        public bool Ready(DateTime now) => now >= _next;

        /// <summary>Anota la falla. Devuelve true si este error todavía no se avisó.</summary>
        public bool Fail(DateTime now, string error)
        {
            _next = now + TimeSpan.FromSeconds(Math.Min(_max.TotalSeconds, _first.TotalSeconds * Math.Pow(2, Math.Min(_failures++, 10))));
            var isNew = _said != error;
            _said = error;
            return isNew;
        }

        /// <summary>Anduvo. Devuelve true si venía fallando.</summary>
        public bool Ok()
        {
            var was = _failures > 0;
            _failures = 0; _next = DateTime.MinValue; _said = null;
            return was;
        }
    }

    private static bool IsWebError(Exception e) =>
        e is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException;

    /// <summary>Un paso: se llama cada pocos segundos; hace algo solo cuando toca.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var now = _clock();
        if (now - _lastAsk < AskEvery || !_web.Ready(now)) return;

        ActiveCta cta;
        try
        {
            if (!_registered)
            {
                await _api.RegisterAsync(ct);
                _registered = true;
            }
            cta = await _api.ActiveCtaAsync(ct);
        }
        catch (Exception e) when (IsWebError(e))
        {
            if (ct.IsCancellationRequested) return;
            if (_web.Fail(now, e.Message)) _log($"No se pudo hablar con la web Smogg: {e.Message}. Se reintenta solo; el loot queda guardado.");
            return;
        }
        _lastAsk = now;
        if (_web.Ok()) _log("Se recuperó la conexión con la web Smogg.");

        if (_current != null && (!cta.IsActive || !_current.Is(cta)))
        {
            // lo que le faltaba al CTA anterior se manda igual, aunque la web ya esté en otro
            if (_lastPhase is ActiveCta.Running or ActiveCta.Ended && !_finalDone)
            {
                _current.LeftUtc = now;
                _previous.Add(_current);
            }
            if (!cta.IsActive) _log(_lastPhase == ActiveCta.Running ? "CTA terminado en la web: se cierra el log de CTA." : "Ya no hay CTA activo en la web.");
            _current = null; _lastPhase = ActiveCta.None; _running = false;
        }

        if (cta.IsActive)
        {
            if (_current == null)
            {
                // si es uno que había quedado atrás, se sigue desde donde estaba
                _current = _previous.FirstOrDefault(p => p.Is(cta)) ?? new LootTarget { Cta = cta };
                _previous.Remove(_current);
                _current.LeftUtc = null;
                _finalDone = false; _lastParty = null; _lastLootPush = now;
                _presenceList = -1; _presenceOff = false; _presenceFinal = false;
                _party.Ok(); _loot.Ok(); _presence.Ok();
                if (cta.Phase == ActiveCta.Signups) _log("Hay un CTA con la inscripción abierta en la web. Se mandan los conectados de la guild; el log de CTA arranca cuando cierre la inscripción.");
            }
            _current.Cta = cta;

            _running = cta.Phase == ActiveCta.Running;
            if (cta.Phase != _lastPhase)
            {
                if (cta.Phase == ActiveCta.Running) { _log(CtaStartedMessage); _finalDone = _presenceFinal = false; }
                else if (cta.Phase == ActiveCta.Ended && _lastPhase != ActiveCta.None) _log(CtaEndedMessage);
                _lastPhase = cta.Phase;
            }

            if (_running) await Try(_party, now, "la party del CTA", () => SyncPartyAsync(cta, now, ct), ct);
            await Try(_loot, now, "el loot del CTA", () => SyncLootAsync(cta, now, ct), ct);
            await Try(_presence, now, "los conectados de la guild", () => SyncPresenceAsync(cta, now, ct), ct);
        }

        foreach (var old in _previous.ToList())
        {
            if (now - old.LeftUtc > LootGrace) { _previous.Remove(old); continue; }
            if (await Try(old.Retry, now, "lo último del loot del CTA anterior", () => PushPendingAsync(old, ct), ct)) _previous.Remove(old);
        }
    }

    /// <summary>
    /// Al cerrar el programa: manda el loot que falta sin esperar los 12 minutos. Si no se puede, queda en el archivo de loot
    /// y se manda al volver a abrirlo.
    /// </summary>
    public async Task FinishAsync(CancellationToken ct)
    {
        try
        {
            foreach (var old in _previous) await PushPendingAsync(old, ct);
            if (_current != null && _lastPhase is ActiveCta.Running or ActiveCta.Ended && !_finalDone) await PushPendingAsync(_current!, ct);
        }
        catch (Exception e) when (IsWebError(e) || e is WebRefused)
        {
            _log("No se pudo mandar lo último del loot; queda guardado y se manda al volver a abrir el programa.");
        }
    }

    /// <summary>La web contestó bien pero no tomó los datos (y por qué).</summary>
    private sealed class WebRefused : Exception { public WebRefused(string reason) : base(reason) { } }

    /// <summary>Corre un envío sin que su falla frene a los demás. Devuelve true si salió bien.</summary>
    private async Task<bool> Try(Backoff b, DateTime now, string what, Func<Task> send, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !b.Ready(now)) return false;
        try
        {
            await send();
            if (b.Ok()) _log($"Se recuperó el envío: {what}.");
            return true;
        }
        catch (WebRefused e)
        {
            if (b.Fail(now, e.Message)) _log($"La web no tomó {what} todavía ({e.Message}). Se reintenta solo.");
        }
        catch (Exception e) when (IsWebError(e))
        {
            if (ct.IsCancellationRequested) return false;
            var hint = e.Message.Contains("hora inválida", StringComparison.Ordinal) ? " Revisá que el reloj de la PC esté en hora." : string.Empty;
            if (b.Fail(now, e.Message)) _log($"No se pudo mandar {what}: {e.Message}.{hint} Se reintenta solo; lo demás sigue.");
        }
        return false;
    }

    private async Task SyncPartyAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        List<string> names;
        lock (_d.Sync)
        {
            if (_d.Party.Uncertain) return;   // alguien salió y puede haber sido uno mismo
            names = _d.Party.Snapshot().Select(p => p.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
        var key = string.Join('\n', names);
        if (key == _lastParty) return;
        if (_lastParty == null && names.Count == 0) { _lastParty = key; return; } // sin party y nunca mandé una: nada que decir
        if (await _api.PushPartyAsync(cta, names, now, ct) is string reason) throw new WebRefused(reason);
        _lastParty = key;
        _log($"Party enviada a la web ({names.Count}).");
    }

    private async Task SyncLootAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        if (cta.Phase == ActiveCta.Signups) return;

        var ended = cta.Phase == ActiveCta.Ended;
        if (ended ? _finalDone : now - _lastLootPush < LootEvery) return;

        await PushPendingAsync(_current!, ct);
        _lastLootPush = now;
        if (ended) _finalDone = true;
    }

    private async Task PushPendingAsync(LootTarget t, CancellationToken ct)
    {
        if (_d.Loot == null || t.Full) return;
        var from = (t.Cta.CreatedUtc ?? _clock().AddHours(-3)) - LootMargin;
        List<LootLine> pending;
        lock (_d.Sync) pending = _d.Loot.Pending(t.SentUpTo, from).Where(l => t.LeftUtc == null || l.TimeUtc <= t.LeftUtc).ToList();

        for (int i = 0; i < pending.Count; i += BatchSize)
        {
            var batch = pending.GetRange(i, Math.Min(BatchSize, pending.Count - i));
            int accepted; string? reason;
            try { (accepted, reason) = await _api.PushLootAsync(t.Cta, batch, ct); }
            catch (HttpRequestException e) when (e.Message.Contains("demasiadas líneas", StringComparison.Ordinal))
            {
                t.Full = true;
                _log("La web llegó al máximo de líneas de loot para este CTA: no se manda más loot de este CTA.");
                return;
            }
            if (reason != null) throw new WebRefused(reason);
            t.SentUpTo = batch[^1].N;
            _log($"Loot enviado a la web: {accepted} de {batch.Count} líneas."
                 + (accepted < batch.Count ? " Las demás tenían una hora fuera del CTA: revisá que el reloj de la PC esté en hora." : string.Empty));
        }
    }

    /// <summary>
    /// Conexiones de la guild desde que se abre la inscripción hasta que termina el CTA (y una última vez al terminar): primero el estado
    /// de todos (si llegó la lista al entrar con el personaje) y después cada conexión / desconexión.
    /// </summary>
    private async Task SyncPresenceAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        if (_presenceOff || (cta.Phase == ActiveCta.Ended && _presenceFinal)) return;

        string? guild; int listVersion; IReadOnlyList<PresenceChange> full, pending; int last;
        lock (_d.Sync)
        {
            guild = _d.Guild.Guild; listVersion = _d.Guild.ListVersion; last = _d.Guild.LastN;
            full = _d.Guild.ListAtUtc != null ? _d.Guild.State(now) : Array.Empty<PresenceChange>();
            pending = _d.Guild.Pending(_presenceUpTo);
        }
        if (guild == null) return;   // todavía no se sabe de qué guild es el personaje
        if (guild != _presenceGuild) { _presenceGuild = guild; _presenceList = -1; }

        if (_presenceList != listVersion && full.Count > 0)
        {
            for (int i = 0; i < full.Count; i += PresenceBatch)
            {
                await PushPresenceAsync(cta, guild, i == 0, full.Skip(i).Take(PresenceBatch).ToList(), ct);
                if (_presenceOff) return;
            }
            _presenceList = listVersion; _presenceUpTo = last;
            _log($"Conectados de {guild} enviados a la web ({full.Count(c => c.Online)} de {full.Count}).");
        }
        else
        {
            if (_presenceList < 0) _presenceList = listVersion;   // sin lista: solo los cambios que se vean desde ahora
            pending = pending.Where(c => c.Guild == guild).ToList();
            for (int i = 0; i < pending.Count; i += PresenceBatch)
            {
                var batch = pending.Skip(i).Take(PresenceBatch).ToList();
                await PushPresenceAsync(cta, guild, false, batch, ct);
                if (_presenceOff) return;
                _presenceUpTo = batch[^1].N;
            }
            if (pending.Count > 0) _log($"Conexiones de {guild} enviadas a la web: {pending.Count}.");
        }
        if (cta.Phase == ActiveCta.Ended) _presenceFinal = true;
    }

    private async Task PushPresenceAsync(ActiveCta cta, string guild, bool full, IReadOnlyList<PresenceChange> rows, CancellationToken ct)
    {
        var (_, reason) = await _api.PushPresenceAsync(cta, guild, full, rows, ct);
        if (reason == null) return;
        if (reason != "off") throw new WebRefused(reason);
        _presenceOff = true;   // la web no lo usa
        _log("La web no usa las conexiones de la guild en este CTA.");
    }
}
