using System.Text;
using System.Text.Json;
using AlbionRecolector.Albion;

namespace AlbionRecolector.Export;

/// <summary>
/// Copia en disco del loot (LootPendiente.jsonl, una línea JSON por loot), para no perderlo si el programa se cierra antes de
/// mandarlo. Solo agrega al final, así que guardar es barato. Al abrir se carga lo de los últimos días: la web ignora los
/// números de línea que ya recibió, así que volver a mandarlo no duplica.
/// </summary>
public sealed class LootFile
{
    public const string FileName = "LootPendiente.jsonl";
    /// <summary>La web solo ofrece CTA creados hace menos de 3 días: lo más viejo ya no sirve.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(3);

    private readonly string _path;
    private readonly AlbionDispatcher _d;
    private readonly Action<string> _log;
    private int _savedN;
    private bool _warned;

    public LootFile(string folder, AlbionDispatcher dispatcher, Action<string> log)
    {
        _path = Path.Combine(folder, FileName);
        _d = dispatcher;
        _log = log;
    }

    /// <summary>Carga lo guardado y saca del archivo lo viejo. Devuelve cuántas líneas cargó.</summary>
    public int Load(DateTime nowUtc)
    {
        if (_d.Loot == null || !File.Exists(_path)) return 0;
        var lines = new List<LootLine>();
        try
        {
            foreach (var text in File.ReadLines(_path))
            {
                try
                {
                    // un corte de luz puede dejar la última línea por la mitad: se saltea
                    if (JsonSerializer.Deserialize<LootLine>(text) is { ByName: not null, ItemId: not null } l && nowUtc - l.TimeUtc < Keep) lines.Add(l);
                }
                catch (JsonException) { }
            }
            lines = lines.DistinctBy(l => l.N).OrderBy(l => l.N).TakeLast(LootTracker.MaxLines).ToList();
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, Serialize(lines));
            File.Move(tmp, _path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"No se pudo leer o limpiar {FileName}: {e.Message}");
        }
        lock (_d.Sync)
        {
            _d.Loot.Restore(lines);
            _savedN = _d.Loot.LastN;
        }
        return lines.Count;
    }

    /// <summary>Agrega al archivo el loot nuevo. Si no puede escribir, lo intenta de nuevo en la próxima vuelta.</summary>
    public void Flush()
    {
        if (_d.Loot == null) return;
        IReadOnlyList<LootLine> fresh;
        lock (_d.Sync) fresh = _d.Loot.LastN == _savedN ? Array.Empty<LootLine>() : _d.Loot.Pending(_savedN, DateTime.MinValue);
        if (fresh.Count == 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // el salto de línea va adelante: si la escritura anterior quedó cortada, no se pega con esta
            File.AppendAllText(_path, "\n" + Serialize(fresh));
            _savedN = fresh[^1].N;
            _warned = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_warned) _log($"No se pudo guardar el loot en {_path}: {e.Message}");
            _warned = true;
        }
    }

    private static string Serialize(IEnumerable<LootLine> lines)
    {
        var sb = new StringBuilder();
        foreach (var l in lines) sb.Append(JsonSerializer.Serialize(l)).Append('\n');
        return sb.ToString();
    }
}
