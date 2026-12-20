using AlbionRecolector.Albion;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Mantiene la web al día durante un CTA: pregunta si hay uno activo (inscripciones, en curso, o terminado hace menos
/// de 2 h), manda la party cuando cambia (solo con el CTA en curso: desde que cierra la inscripción hasta que termina)
/// y el loot cada ~12 minutos y una última vez cuando el CTA termina.
/// Los lotes son idempotentes: el servidor ignora un número de línea que ya recibió, así que reintentar no duplica.
/// </summary>
public sealed class CtaSync
{
    public static readonly TimeSpan LootEvery = TimeSpan.FromMinutes(12);
    public static readonly TimeSpan AskEvery = TimeSpan.FromMinutes(1);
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
    private (string Guild, long Run)? _run;
    private string _lastPhase = ActiveCta.None;
    private DateTime _lastLootPush;
    private int _sentUpTo;
    private bool _finalDone;
    private string? _lastParty;
    private int _presenceUpTo;
    private int _presenceList = -1;
    private string? _presenceGuild;
    private bool _presenceOff;
    private volatile bool _running;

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

    /// <summary>Un paso: se llama cada pocos segundos; hace algo solo cuando toca.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var now = _clock();
        try
        {
            if (!_registered)
            {
                await _api.RegisterAsync(ct);
                _registered = true;
            }

            if (now - _lastAsk < AskEvery) return;
            _lastAsk = now;

            var cta = await _api.ActiveCtaAsync(ct);
            if (!cta.IsActive)
            {
                if (_run != null) _log(_lastPhase == ActiveCta.Running ? "CTA terminado en la web: se cierra el log de CTA." : "Ya no hay CTA activo en la web.");
                _run = null; _lastPhase = ActiveCta.None; _running = false;
                return;
            }
            if (_run != (cta.GuildId, cta.RunId))
            {
                _run = (cta.GuildId, cta.RunId);
                _sentUpTo = 0; _finalDone = false; _lastParty = null; _lastLootPush = now;
                _presenceList = -1; _presenceOff = false;
                _lastPhase = ActiveCta.None;
                if (cta.Phase == ActiveCta.Signups) _log("Hay un CTA con la inscripción abierta en la web. El log de CTA arranca cuando cierre la inscripción.");
            }

            _running = cta.Phase == ActiveCta.Running;
            if (cta.Phase != _lastPhase)
            {
                if (cta.Phase == ActiveCta.Running) _log(CtaStartedMessage);
                else if (cta.Phase == ActiveCta.Ended && _lastPhase != ActiveCta.None) _log(CtaEndedMessage);
            }
            if (_running) await SyncPartyAsync(cta, now, ct);
            await SyncLootAsync(cta, now, ct);
            await SyncPresenceAsync(cta, now, ct);
            _lastPhase = cta.Phase;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            if (ct.IsCancellationRequested) return;
            _lastAsk = DateTime.MinValue; // reintenta en el próximo paso
            _log($"No se pudo hablar con la web Smogg: {e.Message}");
        }
    }

    private IReadOnlyList<PartyPlayer> SnapshotParty()
    {
        lock (_d.Sync) return _d.Party.Snapshot();
    }

    private async Task SyncPartyAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        var names = SnapshotParty().Select(p => p.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var key = string.Join('\n', names);
        if (key == _lastParty) return;
        if (_lastParty == null && names.Count == 0) { _lastParty = key; return; } // sin party y nunca mandé una: nada que decir
        await _api.PushPartyAsync(cta, names, now, ct);
        _lastParty = key;
        _log($"Party enviada a la web ({names.Count}).");
    }

    private async Task SyncLootAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        if (_d.Loot == null || cta.Phase == ActiveCta.Signups) return;

        var ended = cta.Phase == ActiveCta.Ended;
        var due = ended ? !_finalDone : now - _lastLootPush >= LootEvery;
        if (!due) return;

        var from = (cta.CreatedUtc ?? DateTime.UtcNow.AddHours(-3)) - LootMargin;
        IReadOnlyList<LootLine> pending;
        lock (_d.Sync) pending = _d.Loot.Pending(_sentUpTo, from);

        for (int i = 0; i < pending.Count; i += BatchSize)
        {
            var batch = pending.Skip(i).Take(BatchSize).ToList();
            var (accepted, reason) = await _api.PushLootAsync(cta, batch, ct);
            if (reason != null) { _log($"La web no tomó el loot todavía ({reason})."); break; }
            _sentUpTo = batch[^1].N;
            _log($"Loot enviado a la web: {accepted} de {batch.Count} líneas.");
        }
        _lastLootPush = now;
        if (ended) _finalDone = true;
    }

    /// <summary>
    /// Conexiones de la guild mientras el CTA está cerrado y sin terminar (y una última vez al terminar): primero el estado
    /// de todos (si llegó la lista al entrar con el personaje) y después cada conexión / desconexión.
    /// </summary>
    private async Task SyncPresenceAsync(ActiveCta cta, DateTime now, CancellationToken ct)
    {
        if (_presenceOff || cta.Phase == ActiveCta.Signups) return;
        if (cta.Phase == ActiveCta.Ended && _lastPhase == ActiveCta.Ended && _presenceList >= 0) return;   // ya se mandó lo último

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
                var (_, reason) = await _api.PushPresenceAsync(cta, guild, i == 0, full.Skip(i).Take(PresenceBatch).ToList(), ct);
                if (reason != null) { NoPresence(reason); return; }
            }
            _presenceList = listVersion; _presenceUpTo = last;
            _log($"Conectados de {guild} enviados a la web ({full.Count(c => c.Online)} de {full.Count}).");
            return;
        }
        if (_presenceList < 0) _presenceList = listVersion;   // sin lista: solo los cambios que se vean desde ahora
        pending = pending.Where(c => c.Guild == guild).ToList();
        for (int i = 0; i < pending.Count; i += PresenceBatch)
        {
            var batch = pending.Skip(i).Take(PresenceBatch).ToList();
            var (_, reason) = await _api.PushPresenceAsync(cta, guild, false, batch, ct);
            if (reason != null) { NoPresence(reason); return; }
            _presenceUpTo = batch[^1].N;
        }
        if (pending.Count > 0) _log($"Conexiones de {guild} enviadas a la web: {pending.Count}.");
    }

    private void NoPresence(string reason)
    {
        // "signups": todavía no cerró la inscripción; "ended": terminó hace rato; "off": la web no lo usa
        if (reason == "off") _presenceOff = true;
        _log($"La web no tomó las conexiones todavía ({reason}).");
    }
}
