using System.Text.Json;
using System.Text.Json.Serialization;
using AlbionRecolector.Albion;

namespace AlbionRecolector.Export;

/// <summary>
/// Escribe los mismos archivos que la copia Smogg SA en %USERPROFILE%\Smogg-SA, que es la carpeta que conecta
/// la web Smogg (Pestañas y recolector → Importar de StatisticsAnalysis → Automático, y CTA → Cargar party del juego):
///  - Vaults.json                 pestañas del banco / cofre de la guild (formato de StatisticsAnalysis)
///  - EstimatedMarketValues.json  estimados del juego por ítem y calidad (formato de StatisticsAnalysis)
///  - Party.json                  la party y el equipo de cada uno (formato del botón "Capturar party para Smogg")
/// La web no cambia: lee estos archivos igual que los de Smogg SA. No se manda nada a internet.
/// </summary>
public sealed class SmoggFolder
{
    public const string VaultsFile = "Vaults.json";
    public const string EstimatesFile = "EstimatedMarketValues.json";
    public const string PartyFile = "Party.json";
    /// <summary>Log de energía sifonada de la guild, en el formato del log de Albion que carga el bot (a la web va por CloudExporter, kind "embo").</summary>
    public const string SiphonedFile = "EnergiaSifonada.txt";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public SmoggFolder(string folder)
    {
        Folder = folder;
    }

    public string Folder { get; }

    /// <summary>Carpeta de antes (y de Smogg SA). Se usa solo con --carpeta, o para pasar a la temporal lo que había.</summary>
    public static string LegacyFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Smogg-SA");

    /// <summary>
    /// Carpeta por defecto: temporal (%TEMP%\AlbionRecolector). Ahí queda solo lo que la web todavía no tiene: las pestañas
    /// ya enviadas se borran del archivo, y los estimados guardan qué valor ya tiene la web para no repetirlo.
    /// </summary>
    public static string TempFolder => Path.Combine(Path.GetTempPath(), "AlbionRecolector");

    /// <summary>true si en la carpeta hay algo de una corrida anterior.</summary>
    public bool HasData => new[] { VaultsFile, EstimatesFile, PartyFile, SiphonedFile }.Any(f => File.Exists(Path.Combine(Folder, f)));

    // ---------- formato de los archivos ----------

    public sealed class VaultDto
    {
        public string Location { get; set; } = string.Empty;
        public string MainLocationIndex { get; set; } = string.Empty;
        public int MapType { get; set; }

        /// <summary>Extras de AlbionRecolector: tipo de lugar (ho, isla, ciudad), mapa y texto del juego; sin el campo, no se sabe.</summary>
        public string? Kind { get; set; }
        public string? MapId { get; set; }
        public string? MapName { get; set; }
        public string? Raw { get; set; }
        public List<VaultContainerDto> VaultContainer { get; set; } = new();
    }

    public sealed class VaultContainerDto
    {
        public DateTime LastUpdate { get; set; }
        public Guid Guid { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public List<ContainerItemDto> Items { get; set; } = new();

        /// <summary>Extra de AlbionRecolector (la web lo ignora): suma de los estimados de lo que había al abrirla.</summary>
        public long? EstimatedSilver { get; set; }

        /// <summary>Extra de AlbionRecolector (la web lo ignora): true = cofre de la guild, false = banco; sin el campo, no se sabe.</summary>
        public bool? IsGuild { get; set; }

        /// <summary>Solo en los envíos: true = la web no sigue esta pestaña y van sus datos sin los ítems (Slots = cuántos casilleros tiene).</summary>
        public bool? Head { get; set; }
        public int? Slots { get; set; }
    }

    public sealed class ContainerItemDto
    {
        [JsonPropertyName("I")] public int ItemIndex { get; set; }
        [JsonPropertyName("Q")] public int Quantity { get; set; }
    }

    public sealed class EstimateDto
    {
        [JsonPropertyName("Name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("EstValues")] public List<EstimateValueDto> EstValues { get; set; } = new();
    }

    public sealed class EstimateValueDto
    {
        [JsonPropertyName("TS")] public long Ticks { get; set; }
        [JsonPropertyName("MV")] public long ValueInternal { get; set; }
        [JsonPropertyName("Q")] public int Quality { get; set; }

        /// <summary>Extra de AlbionRecolector (la web y SA lo ignoran): valor y fecha (ticks) que ya tiene la web, para no repetirlo.</summary>
        [JsonPropertyName("SV")] public long? SentValue { get; set; }
        [JsonPropertyName("ST")] public long? SentTicks { get; set; }
    }

    public sealed class PartyDto
    {
        [JsonPropertyName("at")] public string At { get; set; } = string.Empty;
        [JsonPropertyName("members")] public List<string> Members { get; set; } = new();
        [JsonPropertyName("players")] public List<PartyPlayerDto> Players { get; set; } = new();

        /// <summary>Qué programa lo escribió (la web lo ignora; sirve para saber si lo hizo Smogg SA o este).</summary>
        [JsonPropertyName("by")] public string By { get; set; } = "AlbionRecolector";
    }

    public sealed class PartyPlayerDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("equipment")] public Dictionary<string, string>? Equipment { get; set; }
    }

    // ---------- de los lectores al formato ----------

    public static List<VaultDto> ToDto(IEnumerable<Vault> vaults) => vaults.Select(v => new VaultDto
    {
        Location = v.Location,
        MainLocationIndex = v.ClusterIndex,
        MapType = v.MapType,
        Kind = v.Kind,
        MapId = v.MapId,
        MapName = v.MapName,
        Raw = v.Raw,
        VaultContainer = v.Tabs.Select(t =>
        {
            // si se está terminando de identificar, se guarda la última versión completa
            var (items, silver, at) = t.PendingSlots != null && t.Complete is { } c ? c : (t.Items, t.EstimatedSilver, t.LastUpdate);
            return new VaultContainerDto
            {
                LastUpdate = at == DateTime.MinValue ? DateTime.MinValue : DateTime.SpecifyKind(at, DateTimeKind.Utc),
                Guid = t.Guid,
                Name = t.Name,
                Icon = t.Icon,
                Items = items.Select(i => new ContainerItemDto { ItemIndex = i.ItemIndex, Quantity = i.Quantity }).ToList(),
                EstimatedSilver = silver,
                IsGuild = t.IsGuild
            };
        }).ToList()
    }).ToList();

    public static List<EstimateDto> ToDto(IReadOnlyDictionary<string, Dictionary<int, Estimate>> estimates,
        Func<string, int, Estimate?>? sent = null) => estimates
        .OrderBy(e => e.Key, StringComparer.Ordinal)
        .Select(e => new EstimateDto
        {
            Name = e.Key,
            EstValues = e.Value.OrderBy(q => q.Key).Select(q => new EstimateValueDto
            {
                Ticks = q.Value.SeenUtc.Ticks,
                ValueInternal = q.Value.ValueInternal,
                Quality = q.Key,
                SentValue = sent?.Invoke(e.Key, q.Key)?.ValueInternal,
                SentTicks = sent?.Invoke(e.Key, q.Key)?.SeenUtc.Ticks
            }).ToList()
        }).ToList();

    public static PartyDto ToDto(IReadOnlyList<PartyPlayer> players, DateTime atUtc) => new()
    {
        At = atUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        Members = players.Select(p => p.Name).ToList(),
        Players = players.Select(p => new PartyPlayerDto
        {
            Name = p.Name,
            Equipment = p.Equipment?.ToDictionary(kv => kv.Key, kv => kv.Value)
        }).ToList()
    };

    // ---------- leer lo que ya había (para no pisar lo que guardó Smogg SA o una corrida anterior) ----------

    public void LoadInto(ItemTracker items, VaultTracker vaults, Action<string> log)
    {
        var est = Read<List<EstimateDto>>(EstimatesFile, log);
        foreach (var e in est ?? new())
        {
            foreach (var v in e.EstValues)
            {
                if (v.ValueInternal > 0 && v.Ticks > 0 && v.Ticks <= DateTime.MaxValue.Ticks)
                {
                    items.SetEstimate(e.Name, v.Quality, new Estimate(v.ValueInternal, new DateTime(v.Ticks, DateTimeKind.Utc)));
                }
                if (v.SentValue is long sv && sv > 0 && v.SentTicks is long st && st > 0 && st <= DateTime.MaxValue.Ticks)
                {
                    items.MarkSent(e.Name, v.Quality, new Estimate(sv, new DateTime(st, DateTimeKind.Utc)));
                }
            }
        }
        items.EstimatesChanged = items.EstimateDatesChanged = false;

        var list = Read<List<VaultDto>>(VaultsFile, log);
        foreach (var v in list ?? new())
        {
            var key = string.IsNullOrEmpty(v.MainLocationIndex) ? v.Location : v.MainLocationIndex;
            if (string.IsNullOrEmpty(key)) continue;
            var vault = vaults.GetOrAddVault(key, v.Location);
            vault.MapType = v.MapType;
            (vault.Kind, vault.MapId, vault.MapName, vault.Raw) = (v.Kind, v.MapId, v.MapName, v.Raw);
            foreach (var c in v.VaultContainer)
            {
                if (vault.Tabs.Any(t => t.Guid == c.Guid)) continue;
                vault.Tabs.Add(new VaultTab
                {
                    Guid = c.Guid,
                    Name = c.Name,
                    Icon = c.Icon,
                    LastUpdate = c.LastUpdate,
                    Items = c.Items.Select(i => new SlotItem(i.ItemIndex, i.Quantity)).ToList(),
                    EstimatedSilver = c.EstimatedSilver,
                    IsGuild = c.IsGuild
                });
            }
        }
        vaults.Changed = false;

        if (est != null || list != null)
        {
            var tabs = list?.Sum(v => v.VaultContainer.Count) ?? 0;
            log($"Se cargó lo que había en {Folder}: {est?.Count ?? 0} ítems con estimado, {tabs} pestañas.");
        }
    }

    private T? Read<T>(string name, Action<string> log) where T : class
    {
        var path = Path.Combine(Folder, name);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            log($"No se pudo leer {name} ({e.Message}); se va a reemplazar.");
            return null;
        }
    }

    // ---------- energía sifonada (texto con tabulaciones: "Date" "Player" "Reason" "Amount" "Guild") ----------
    // "Guild" se agregó al final (el bot busca las columnas por nombre, así que lee igual los archivos de antes)

    public const string SiphonedHeader = "\"Date\"\t\"Player\"\t\"Reason\"\t\"Amount\"\t\"Guild\"";

    public static string ToText(IReadOnlyList<SiphonedEntry> entries)
    {
        var sb = new System.Text.StringBuilder(SiphonedHeader).Append('\n');
        foreach (var e in entries)
        {
            sb.Append('"').Append(e.WhenUtc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append("\"\t\"")
              .Append(Clean(e.Player)).Append("\"\t\"").Append(e.Amount > 0 ? "Deposit" : "Withdrawal").Append("\"\t\"")
              .Append(e.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("\"\t\"")
              .Append(Clean(e.Guild)).Append("\"\n");
        }
        return sb.ToString();
    }

    private static string Clean(string s) => s.Replace('"', '\'').Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Lee las filas de un EnergiaSifonada.txt anterior. El archivo guarda segundos enteros.</summary>
    public static List<SiphonedEntry> ParseText(string text)
    {
        var result = new List<SiphonedEntry>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.TrimEnd('\r').Split('\t').Select(c => c.Trim().Trim('"')).ToArray();
            if (cols.Length < 4) continue;
            if (!DateTime.TryParseExact(cols[0], "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var when)) continue;
            if (!long.TryParse(cols[3], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var amount)) continue;
            result.Add(new SiphonedEntry(when.Ticks, cols[1], amount, cols.Length > 4 ? cols[4] : string.Empty));
        }
        return result;
    }

    public void LoadSiphoned(SiphonedTracker siphoned, Action<string> log)
    {
        var path = Path.Combine(Folder, SiphonedFile);
        if (!File.Exists(path)) return;
        try
        {
            var n = siphoned.Restore(ParseText(File.ReadAllText(path)));
            if (n > 0) log($"Se cargaron {n} movimientos de energía sifonada de {SiphonedFile}.");
        }
        catch (IOException e) { log($"No se pudo leer {SiphonedFile} ({e.Message}); se va a reemplazar."); }
    }

    public void WriteText(string name, string text)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    // ---------- escribir ----------

    public void Write<T>(string name, T value)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, true); // la web puede estar leyendo: nunca queda a medio escribir
    }
}
