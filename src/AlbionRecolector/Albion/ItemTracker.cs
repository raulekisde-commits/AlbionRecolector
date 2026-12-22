namespace AlbionRecolector.Albion;

/// <summary>Un ítem que el servidor mostró (en un cofre, inventario, loot…): su id de objeto, qué es y cuántos.</summary>
public readonly record struct SeenItem(int ItemIndex, int Quantity, int Quality, long EstimatedInternal);

/// <summary>Estimated Market Value de un ítem en una calidad: plata × 10000 por unidad, y cuándo se vio.</summary>
public readonly record struct Estimate(long ValueInternal, DateTime SeenUtc);

/// <summary>
/// Ítems vistos y "Estimated Market Value" que manda el servidor del juego con cada ítem.
/// Calidades como en StatisticsAnalysis (y como las lee la web): -1 sin calidad (materiales), 0 Normal … 4 Obra maestra.
/// </summary>
public sealed class ItemTracker
{
    public const int NoQuality = -1;
    public const long InternalFactor = 10_000;
    private const int MaxSeenItems = 200_000;

    private readonly IGameData _game;
    private readonly Dictionary<long, SeenItem> _seen = new();
    private readonly Dictionary<string, Dictionary<int, Estimate>> _estimates = new(StringComparer.Ordinal);

    public ItemTracker(IGameData game)
    {
        _game = game;
    }

    /// <summary>El ítem figura en la lista del juego (o no hay lista cargada para saberlo).</summary>
    public bool IsKnown(int itemIndex) => !_game.HasItems || _game.ItemName(itemIndex) != null;

    public bool EstimatesChanged { get; set; }

    /// <summary>Solo cambió la fecha de algún estimado (mismo valor visto otra vez): se guarda cada tanto, no en cada vuelta.</summary>
    public bool EstimateDatesChanged { get; set; }

    public IReadOnlyDictionary<string, Dictionary<int, Estimate>> Estimates => _estimates;

    private readonly Dictionary<string, Dictionary<int, Estimate>> _sent = new(StringComparer.Ordinal);

    /// <summary>El estimado de ese ítem y calidad que ya aceptó la web (null = nunca se mandó).</summary>
    public Estimate? SentEstimate(string uniqueName, int quality) =>
        _sent.TryGetValue(uniqueName, out var byQ) && byQ.TryGetValue(quality, out var e) ? e : null;

    /// <summary>Anota que la web ya tiene este estimado (para no volver a mandarlo).</summary>
    public void MarkSent(string uniqueName, int quality, Estimate value)
    {
        if (!_sent.TryGetValue(uniqueName, out var byQ)) _sent[uniqueName] = byQ = new Dictionary<int, Estimate>();
        byQ[quality] = value;
    }

    /// <summary>packetQuality: 1..5 como llega en el paquete (0 o null = sin calidad).</summary>
    public void OnNewItem(long objectId, int itemIndex, int quantity, long estimatedInternal, int? packetQuality, DateTime nowUtc)
    {
        if (itemIndex <= 0) return;
        int quality = packetQuality is >= 1 and <= 5 ? packetQuality.Value - 1 : NoQuality;

        if (_seen.Count >= MaxSeenItems) _seen.Clear(); // memoria acotada: lo viejo ya se usó
        _seen[objectId] = new SeenItem(itemIndex, quantity, quality, estimatedInternal);

        if (estimatedInternal > 0 && _game.ItemName(itemIndex) is string name)
        {
            SetEstimate(name, quality, new Estimate(estimatedInternal, nowUtc));
        }
    }

    /// <summary>
    /// Al entrar a otro mapa los ids de objeto son de otro servidor: se olvidan los de antes, para no confundir
    /// un ítem nuevo con uno viejo que tenía el mismo id.
    /// </summary>
    public void ForgetObjects() => _seen.Clear();

    public SeenItem? Get(long objectId) => _seen.TryGetValue(objectId, out var s) ? s : null;

    /// <summary>Carga o actualiza un estimado; si ya hay uno más nuevo para esa calidad, se queda el nuevo.</summary>
    public void SetEstimate(string uniqueName, int quality, Estimate value)
    {
        if (!_estimates.TryGetValue(uniqueName, out var byQuality))
        {
            _estimates[uniqueName] = byQuality = new Dictionary<int, Estimate>();
        }
        if (byQuality.TryGetValue(quality, out var old) && old.SeenUtc > value.SeenUtc) return;
        if (old == value) return;
        byQuality[quality] = value;
        if (old.ValueInternal == value.ValueInternal) EstimateDatesChanged = true;
        else EstimatesChanged = true;
    }
}
