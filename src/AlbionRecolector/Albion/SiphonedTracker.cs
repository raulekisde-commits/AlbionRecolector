namespace AlbionRecolector.Albion;

/// <summary>Un movimiento del log de energía sifonada de la guild. Cantidad con signo: depósito +, retiro −.</summary>
/// <summary>Guild: de qué guild es el log (Smogg / Smogged); "" si no se supo (archivos viejos o sin la lista de guild).</summary>
public sealed record SiphonedEntry(long Ticks, string Player, long Amount, string Guild = "")
{
    public DateTime WhenUtc => new(Math.Clamp(Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
}

/// <summary>
/// Log de la cuenta de la guild (ventana de la guild, pestaña de energía sifonada), como en StatisticsAnalysis:
/// la petición GetGuildAccountLogs dice qué pestaña se abrió y la respuesta trae esa página del log
/// (usuarios, cantidades y fechas en paralelo). Solo se guarda si la última pestaña pedida es la de energía.
/// Abrir el log varias veces, o recorrer sus páginas, trae filas repetidas: se descartan por (jugador, cantidad, fecha exacta),
/// la misma clave que usa StatisticsAnalysis. Una fila guardada sin guild (archivo viejo, o log abierto antes de saber la guild)
/// y la misma fila con guild son un solo movimiento: queda la que tiene guild (si no, el bot la cargaría dos veces).
/// </summary>
public sealed class SiphonedTracker
{
    /// <summary>El servidor manda las cantidades en punto fijo (valor × 10000).</summary>
    private const long FixPointScale = 10_000;

    private readonly int _energyTab;
    private readonly HashSet<(string Guild, string Player, long Amount, long Ticks)> _seen = new();
    private readonly List<SiphonedEntry> _entries = new();
    private int? _currentTab;
    private bool _merged;

    public SiphonedTracker(int energyTab)
    {
        _energyTab = energyTab;
    }

    public bool Changed { get; set; }

    public IReadOnlyList<SiphonedEntry> Entries => _entries;

    public int? CurrentTab => _currentTab;

    public void OnRequest(int? tab)
    {
        if (tab is int t) _currentTab = t;
    }

    /// <summary>Carga lo que ya había guardado en el archivo (sin marcar cambios). Devuelve cuántas filas nuevas entraron.</summary>
    public int Restore(IEnumerable<SiphonedEntry> entries)
    {
        _merged = false;
        int added = entries.Count(Add);
        Changed = _merged; // si el archivo traía la misma fila con y sin guild, se vuelve a escribir ya limpio
        return added;
    }

    /// <summary>Procesa una respuesta. Devuelve cuántas filas eran nuevas, o null si no era la pestaña de energía.</summary>
    public int? OnLogs(IReadOnlyList<string> users, IReadOnlyList<long> quantities, IReadOnlyList<long> timestamps, string? guild = null)
    {
        if (_currentTab != _energyTab) return null;
        // tres listas en paralelo: si no coinciden el paquete no se entiende y no se adivina (igual que SA)
        if (users.Count != quantities.Count || users.Count != timestamps.Count) return null;

        int added = 0;
        _merged = false;
        for (int i = 0; i < users.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(users[i])) continue;
            // el servidor manda lo más nuevo primero; no se usa el orden: al guardar se ordena por fecha
            if (Add(new SiphonedEntry(timestamps[i], users[i].Trim(), quantities[i] / FixPointScale, guild?.Trim() ?? string.Empty))) added++;
        }
        if (added > 0 || _merged) Changed = true;
        return added;
    }

    private bool Add(SiphonedEntry e)
    {
        // el archivo guarda segundos: se redondea acá para que lo leído del archivo y lo recién visto den la misma clave
        e = e with { Ticks = e.Ticks - e.Ticks % TimeSpan.TicksPerSecond };
        if (e.Amount == 0 || string.IsNullOrWhiteSpace(e.Player)) return false;
        // con dos guilds (Smogg y Smogged) puede haber la misma fila en los dos logs: la guild es parte de la clave
        var player = e.Player.ToLowerInvariant();
        if (e.Guild.Length == 0 && _entries.Any(x => x.Ticks == e.Ticks && x.Amount == e.Amount && x.Guild.Length > 0
                && string.Equals(x.Player, e.Player, StringComparison.OrdinalIgnoreCase)))
        {
            _merged = true;
            return false; // ya está, y con guild
        }
        if (!_seen.Add((e.Guild.ToLowerInvariant(), player, e.Amount, e.Ticks))) return false;
        if (e.Guild.Length > 0 && _seen.Remove((string.Empty, player, e.Amount, e.Ticks)))
        {
            // la misma fila estaba sin guild: se completa en vez de sumar otra
            var i = _entries.FindIndex(x => x.Ticks == e.Ticks && x.Amount == e.Amount && x.Guild.Length == 0
                && string.Equals(x.Player, e.Player, StringComparison.OrdinalIgnoreCase));
            _entries[i] = e;
            _merged = true;
            return false;
        }
        _entries.Add(e);
        return true;
    }

    /// <summary>Todo lo visto, de la fecha más vieja a la más nueva.</summary>
    public IReadOnlyList<SiphonedEntry> Snapshot() =>
        _entries.OrderBy(e => e.Ticks).ThenBy(e => e.Player, StringComparer.OrdinalIgnoreCase).ToList();
}
