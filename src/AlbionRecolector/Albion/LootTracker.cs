namespace AlbionRecolector.Albion;

/// <summary>Una línea del loot logger: quién agarró qué y de quién. Mismas columnas que el log de StatisticsAnalysis.</summary>
public sealed record LootLine(
    int N, DateTime TimeUtc,
    string ByAlliance, string ByGuild, string ByName,
    string ItemId, string ItemName, int Quantity,
    string FromAlliance, string FromGuild, string FromName,
    string Region);

/// <summary>
/// Loot logger: cada OtherGrabbedLoot trae de quién (cuerpo o cofre), quién lo agarró, el ítem y la cantidad.
/// La guild y la alianza no vienen en ese evento: se aprenden de NewCharacter cuando se ve a cada jugador cerca.
/// La plata (esPlata) no se anota. Solo escucha; no cambia nada del juego.
/// </summary>
public sealed class LootTracker
{
    public const int MaxLines = 50000;
    private static readonly DateTime NumberEpoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IGameData _game;
    private readonly string _region;
    private readonly Dictionary<string, (string Guild, string Alliance)> _affiliation = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LootLine> _lines = new();
    private int _lastN;

    public LootTracker(IGameData game, string region)
    {
        _game = game;
        _region = region;
    }

    public int Count => _lines.Count;

    /// <summary>Líneas viejas descartadas por pasar MaxLines (Program avisa cuando deja de ser 0).</summary>
    public int Dropped { get; private set; }

    public int LastN => _lastN;

    /// <summary>Carga el loot guardado por una corrida anterior; los números nuevos siguen después del último.</summary>
    public void Restore(IEnumerable<LootLine> lines)
    {
        _lines.InsertRange(0, lines.OrderBy(l => l.N));
        if (_lines.Count > 0) _lastN = Math.Max(_lastN, _lines.Max(l => l.N));
    }

    public void OnNewCharacter(string? name, string? guild, string? alliance)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        _affiliation[name] = (guild ?? string.Empty, alliance ?? string.Empty);
    }

    public void OnLoot(string? fromName, string? looterName, bool isSilver, int itemIndex, int quantity, DateTime nowUtc)
    {
        if (isSilver || string.IsNullOrWhiteSpace(looterName) || quantity < 1 || itemIndex <= 0) return;
        if (_lines.Count >= MaxLines)
        {
            // se descarta lo más viejo, de a mil para no mover la lista en cada línea
            _lines.RemoveRange(0, 1000);
            Dropped += 1000;
        }

        var itemId = _game.ItemName(itemIndex) ?? $"UNKNOWN_{itemIndex}";
        var by = Affiliation(looterName);
        var from = Affiliation(fromName);
        _lines.Add(new LootLine(
            NextNumber(nowUtc), nowUtc,
            by.Alliance, by.Guild, looterName,
            itemId, _game.ItemEnglishName(itemIndex) ?? itemId, quantity,
            from.Alliance, from.Guild, fromName ?? string.Empty,
            _region));
    }

    /// <summary>
    /// Número de línea que no se repite ni entre corridas del programa (el servidor ignora un número ya recibido):
    /// décimas de segundo desde 2026, siempre creciente.
    /// </summary>
    private int NextNumber(DateTime nowUtc)
    {
        var tenths = (long)((nowUtc - NumberEpoch).TotalMilliseconds / 100);
        _lastN = (int)Math.Min(Math.Max(tenths, _lastN + 1L), 999_999_999L);
        return _lastN;
    }

    private (string Guild, string Alliance) Affiliation(string? name) =>
        name != null && _affiliation.TryGetValue(name, out var a) ? a : (string.Empty, string.Empty);

    /// <summary>Las líneas con número mayor a <paramref name="afterN"/> y hora desde <paramref name="fromUtc"/>.</summary>
    public IReadOnlyList<LootLine> Pending(int afterN, DateTime fromUtc) =>
        _lines.Where(l => l.N > afterN && l.TimeUtc >= fromUtc).ToList();
}
