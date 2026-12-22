using System.Text.RegularExpressions;

namespace AlbionRecolector.Albion;

/// <summary>Número interno de ítem → nombre único (T8_2H_HOLYSTAFF@2) y número de mapa → nombre.</summary>
public interface IGameData
{
    string? ItemName(int index);
    string? LocationName(string clusterIndex);

    /// <summary>Nombre en inglés del ítem (items.txt); null si no se conoce.</summary>
    string? ItemEnglishName(int index) => null;

    /// <summary>Hay una lista de ítems cargada (sin ella no se puede saber si un número es válido).</summary>
    bool HasItems => false;
}

/// <summary>
/// Datos del juego de ao-data/ao-bin-dumps (items.txt y world.txt), los mismos que usa la web Smogg
/// para traducir los números de Vaults.json. Se bajan una vez por día y se guardan en
/// %LOCALAPPDATA%\AlbionRecolector para poder arrancar sin internet.
/// </summary>
public sealed partial class GameData : IGameData
{
    public const string ItemsUrl = "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/master/formatted/items.txt";
    public const string WorldUrl = "https://raw.githubusercontent.com/ao-data/ao-bin-dumps/master/formatted/world.txt";

    private readonly Dictionary<int, string> _items;
    private readonly Dictionary<string, string> _world;
    private readonly Dictionary<int, string> _names;

    public GameData(Dictionary<int, string> items, Dictionary<string, string> world, Dictionary<int, string>? names = null)
    {
        _items = items;
        _world = world;
        _names = names ?? new Dictionary<int, string>();
    }

    public int ItemCount => _items.Count;

    public bool HasItems => _items.Count >= 1000;

    public string? ItemName(int index) => _items.GetValueOrDefault(index);

    public string? LocationName(string clusterIndex) => _world.GetValueOrDefault(clusterIndex);

    public string? ItemEnglishName(int index) => _names.GetValueOrDefault(index);

    // "   1: UNIQUE_HIDEOUT      : Hideout Construction Kit"
    [GeneratedRegex(@"^\s*(\d+):\s*(\S+)")]
    private static partial Regex ItemLine();

    // "   1: UNIQUE_HIDEOUT      : Hideout Construction Kit" → el texto después del segundo ":"
    [GeneratedRegex(@"^\s*(\d+):\s*\S+\s*:\s*(.+?)\s*$")]
    private static partial Regex ItemNameLine();

    // "3007: Bank of Martlock"
    [GeneratedRegex(@"^\s*([^:\s]+):\s*(.*?)\s*$")]
    private static partial Regex WorldLine();

    public static Dictionary<int, string> ParseItems(string text)
    {
        var d = new Dictionary<int, string>();
        foreach (var line in text.Split('\n'))
        {
            var m = ItemLine().Match(line);
            if (m.Success) d[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value;
        }
        return d;
    }

    public static Dictionary<int, string> ParseItemNames(string text)
    {
        var d = new Dictionary<int, string>();
        foreach (var line in text.Split('\n'))
        {
            var m = ItemNameLine().Match(line);
            if (m.Success) d[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value;
        }
        return d;
    }

    public static Dictionary<string, string> ParseWorld(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var m = WorldLine().Match(line);
            if (m.Success && m.Groups[2].Value.Length > 0) d.TryAdd(m.Groups[1].Value, m.Groups[2].Value);
        }
        return d;
    }

    public static async Task<GameData> LoadAsync(Action<string> log, CancellationToken ct = default)
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlbionRecolector");
        Directory.CreateDirectory(cache);
        var itemsText = await GetCachedAsync(ItemsUrl, Path.Combine(cache, "items.txt"), log, ct);
        var worldText = await GetCachedAsync(WorldUrl, Path.Combine(cache, "world.txt"), log, ct);
        var data = new GameData(ParseItems(itemsText ?? string.Empty), ParseWorld(worldText ?? string.Empty), ParseItemNames(itemsText ?? string.Empty));
        if (data.ItemCount < 1000)
        {
            log("Ojo: no se pudo cargar la lista de ítems (items.txt). Los estimados y el equipo de la party necesitan internet la primera vez.");
        }
        return data;
    }

    private static async Task<string?> GetCachedAsync(string url, string file, Action<string> log, CancellationToken ct)
    {
        var fresh = File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(1);
        if (!fresh)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var text = await http.GetStringAsync(url, ct);
                if (text.Length > 1000)
                {
                    await File.WriteAllTextAsync(file, text, ct);
                    return text;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                log($"No se pudo bajar {Path.GetFileName(file)} ({e.Message}); se usa la copia guardada si hay.");
            }
        }
        return File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : null;
    }
}
