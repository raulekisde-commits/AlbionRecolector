using AlbionRecolector.Albion;

namespace AlbionRecolector.Export;

/// <summary>
/// Mantiene la web al día durante un CTA: pregunta si hay uno activo (inscripciones, en curso, o terminado hace menos
/// de 2 h), manda la party cuando cambia y el loot cada ~12 minutos y una última vez cuando el CTA termina.
/// Los lotes son idempotentes: el servidor ignora un número de línea que ya recibió, así que reintentar no duplica.
/// </summary>
public sealed class CtaSync
{
    public static readonly TimeSpan LootEvery = TimeSpan.FromMinutes(12);
    public static readonly TimeSpan AskEvery = TimeSpan.FromMinutes(1);
    private const int BatchSize = 500;
    private static readonly TimeSpan LootMargin = TimeSpan.FromMinutes(10);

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
                await _api.RegisterAsync(SmoggFolder.ToDto(SnapshotParty(), now), ct);
                _registered = true;
                _log("Instalación registrada en la web Smogg.");
            }

            if (now - _lastAsk < AskEvery) return;
            _lastAsk = now;

            var cta = await _api.ActiveCtaAsync(ct);
            if (!cta.IsActive)
            {
                if (_run != null) _log("Ya no hay CTA activo en la web.");
                _run = null; _lastPhase = ActiveCta.None;
                return;
            }
            if (_run != (cta.GuildId, cta.RunId))
            {
                _run = (cta.GuildId, cta.RunId);
                _sentUpTo = 0; _finalDone = false; _lastParty = null; _lastLootPush = now;
                _log($"CTA activo en la web ({cta.Phase}).");
            }

            await SyncPartyAsync(cta, now, ct);
            await SyncLootAsync(cta, now, ct);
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
}
