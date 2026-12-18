namespace AlbionRecolector.Albion;

/// <summary>Un cambio de conexión de alguien de la guild (o el estado de todos, al recibir la lista).</summary>
public sealed record PresenceChange(int N, string Guild, string Name, bool Online, DateTime AtUtc);

/// <summary>
/// Quién de la guild está conectado. El servidor manda la lista entera una sola vez, al entrar con el personaje
/// (GuildInfo con nombres, conectado y última conexión, en listas paralelas) y después un GuildMemberUpdated por cada
/// cambio (el parámetro "conectado" llega en true o no llega cuando se desconecta). Visto en una captura del 2026-12-18.
/// Cada cambio queda numerado para mandarlo a la web sin repetir.
/// </summary>
public sealed class GuildTracker
{
    private const int MaxChanges = 20_000;

    private readonly Dictionary<string, bool> _online = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PresenceChange> _changes = new();
    private int _n;

    /// <summary>Guild del personaje (de cualquier GuildInfo, aunque no traiga la lista).</summary>
    public string? Guild { get; private set; }

    /// <summary>Hora de la última lista completa; null si el recolector se abrió con el personaje ya adentro.</summary>
    public DateTime? ListAtUtc { get; private set; }

    /// <summary>Sube cada vez que llega una lista completa (para mandar el estado entero de nuevo).</summary>
    public int ListVersion { get; private set; }

    public int MemberCount => _online.Count;

    public int OnlineCount => _online.Count(kv => kv.Value);

    public void OnGuildInfo(string? guild, IReadOnlyList<string> names, IReadOnlyList<bool> online, DateTime nowUtc)
    {
        if (!string.IsNullOrWhiteSpace(guild))
        {
            if (Guild != null && !string.Equals(Guild, guild, StringComparison.Ordinal)) _online.Clear();   // cambió de guild
            Guild = guild.Trim();
        }
        if (names.Count == 0 || names.Count != online.Count || Guild == null) return;   // la versión corta: solo los datos de la guild

        _online.Clear();
        for (int i = 0; i < names.Count; i++)
        {
            var name = names[i]?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            _online[name] = online[i];
            Add(name, online[i], nowUtc);
        }
        ListAtUtc = nowUtc;
        ListVersion++;
    }

    public void OnMemberUpdated(string? name, bool online, DateTime? atUtc, DateTime nowUtc)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || Guild == null) return;
        // también llega para gente que sigue conectada (otras novedades): solo cuenta si cambia el estado
        if (_online.TryGetValue(name, out var was) && was == online) return;
        _online[name] = online;
        var at = atUtc is DateTime a && Math.Abs((a - nowUtc).TotalMinutes) < 10 ? a : nowUtc;
        Add(name, online, at);
    }

    private void Add(string name, bool online, DateTime at)
    {
        _changes.Add(new PresenceChange(++_n, Guild!, name, online, at));
        if (_changes.Count > MaxChanges) _changes.RemoveRange(0, _changes.Count - MaxChanges);
    }

    /// <summary>Cambios con número mayor a <paramref name="after"/>, del más viejo al más nuevo.</summary>
    public IReadOnlyList<PresenceChange> Pending(int after) => _changes.Where(c => c.N > after).ToList();

    /// <summary>El estado actual de todos (para mandarlo entero al empezar el CTA).</summary>
    public IReadOnlyList<PresenceChange> State(DateTime nowUtc) =>
        Guild == null ? Array.Empty<PresenceChange>() : _online.Select(kv => new PresenceChange(0, Guild, kv.Key, kv.Value, nowUtc)).ToList();

    public int LastN => _n;

    public IReadOnlyList<string> OnlineNames => _online.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
}
