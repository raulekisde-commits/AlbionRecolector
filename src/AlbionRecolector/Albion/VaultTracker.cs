namespace AlbionRecolector.Albion;

/// <summary>Un casillero de una pestaña: número interno del ítem y cantidad (0/0 = vacío).</summary>
public readonly record struct SlotItem(int ItemIndex, int Quantity);

/// <summary>Una pestaña del banco o del cofre de la guild.</summary>
public sealed class VaultTab
{
    public required Guid Guid { get; init; }
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    /// <summary>true = cofre de la guild, false = banco personal, null = no se sabe (cargada de un archivo que no lo decía).</summary>
    public bool? IsGuild { get; set; }

    /// <summary>Cuándo se abrió por última vez (DateTime.MinValue = nunca se vio el contenido).</summary>
    public DateTime LastUpdate { get; set; } = DateTime.MinValue;

    public List<SlotItem> Items { get; set; } = new();

    /// <summary>Ids de objeto de los casilleros, mientras falte saber qué ítem es alguno.</summary>
    internal List<long>? PendingSlots { get; set; }

    /// <summary>La última versión completa, mientras se identifica la nueva: es la que se guarda, y la que queda si no se completa.</summary>
    internal (List<SlotItem> Items, long? Silver, DateTime LastUpdate)? Complete { get; set; }

    /// <summary>Valor estimado total (plata) con los estimados de cada ítem al abrirla; null si no se sabe.</summary>
    public long? EstimatedSilver { get; set; }

    /// <summary>Huella del contenido (nombre, ítems y valor) que ya aceptó la web; null = nunca se mandó.</summary>
    public int? SentContent { get; set; }

    /// <summary>LastUpdate de la versión que ya aceptó la web.</summary>
    public DateTime SentUpdate { get; set; } = DateTime.MinValue;

    /// <summary>La web no sigue esta pestaña: se mandan solo sus datos (nombre, lugar, si es personal), sin los ítems.</summary>
    public bool HeadOnly { get; set; }

    /// <summary>Huella de los datos (sin ítems) que ya aceptó la web de una pestaña que no se sigue; null = nunca se mandaron.</summary>
    public int? SentHead { get; set; }

    /// <summary>Huella del contenido actual: si es igual a <see cref="SentContent"/>, la web ya tiene lo mismo.</summary>
    public int ContentKey()
    {
        var h = new HashCode();
        h.Add(Name);
        h.Add(Icon);
        h.Add(EstimatedSilver);
        h.Add(Items.Count);
        foreach (var i in Items) h.Add(i);
        return h.ToHashCode();
    }
}

/// <summary>Un lugar con banco (una ciudad, un hideout…) y sus pestañas.</summary>
public sealed class Vault
{
    public required string ClusterIndex { get; init; }
    public string Location { get; set; } = string.Empty;
    public int MapType { get; set; }

    /// <summary>"ho", "isla" o "ciudad"; null si el juego no lo dice.</summary>
    public string? Kind { get; set; }
    /// <summary>Número y nombre del mapa donde está (0347, Deathwisp Bog); null si no se sabe.</summary>
    public string? MapId { get; set; }
    public string? MapName { get; set; }
    /// <summary>El texto del lugar tal como lo manda el juego.</summary>
    public string? Raw { get; set; }

    /// <summary>El mismo lugar sin sus pestañas (para armar los envíos y los archivos).</summary>
    public Vault CopyWithoutTabs() => new()
    {
        ClusterIndex = ClusterIndex, Location = Location, MapType = MapType, Kind = Kind, MapId = MapId, MapName = MapName, Raw = Raw
    };

    public List<VaultTab> Tabs { get; } = new();
}

/// <summary>
/// Pestañas del banco / cofre de la guild y su contenido, como la pestaña "Storage History" de StatisticsAnalysis:
///  1. Al entrar al banco llega BankVaultInfo / GuildVaultInfo con el lugar y la lista de pestañas (guid, nombre, ícono).
///  2. Al abrir una pestaña llegan los ítems (New*Item, con id de objeto) y AttachItemContainer con los ids de cada casillero.
/// </summary>
public sealed class VaultTracker
{
    private const string PersonalBankName = "@BUILDINGS_T1_BANK";
    private static readonly TimeSpan GiveUpResolving = TimeSpan.FromSeconds(30);

    private readonly IGameData _game;
    private readonly ItemTracker _items;
    private readonly List<Vault> _vaults = new();
    private Vault? _current;

    public VaultTracker(IGameData game, ItemTracker items)
    {
        _game = game;
        _items = items;
    }

    public bool Changed { get; set; }

    public IReadOnlyList<Vault> Vaults => _vaults;

    /// <summary>Se llama cuando una pestaña quedó completa (para avisar en la consola).</summary>
    public event Action<Vault, VaultTab>? TabCaptured;

    /// <summary>Una pestaña no se pudo leer entera (cuántos casilleros faltaron): queda la versión anterior y no se manda.</summary>
    public event Action<Vault, VaultTab, int>? TabIncomplete;

    public static string ClusterOf(string locationString)
    {
        // "6466931c-65a1-4c5d-870b-8724cf2611dc@3007" → "3007"
        int at = locationString.LastIndexOf('@');
        return at >= 0 ? locationString[(at + 1)..] : locationString;
    }

    public Vault GetOrAddVault(string clusterIndex, string? location = null)
    {
        var vault = _vaults.FirstOrDefault(v => v.ClusterIndex == clusterIndex);
        if (vault == null)
        {
            vault = new Vault { ClusterIndex = clusterIndex };
            _vaults.Add(vault);
        }
        if (!string.IsNullOrEmpty(location)) vault.Location = location;
        if (string.IsNullOrEmpty(vault.Location)) vault.Location = _game.LocationName(clusterIndex) ?? clusterIndex;
        return vault;
    }

    public void OnVaultInfo(string locationString, IReadOnlyList<Guid> guids, IReadOnlyList<string> names, IReadOnlyList<string> icons, bool guild)
    {
        if (string.IsNullOrEmpty(locationString)) return;
        var vault = GetOrAddVault(ClusterOf(locationString));
        _current = vault;
        SetPlace(vault, locationString);

        // la lista que manda el juego es la verdad: se quitan las pestañas de ese tipo que ya no existen
        var keep = new HashSet<Guid>(guids);
        vault.Tabs.RemoveAll(t => t.IsGuild == guild && !keep.Contains(t.Guid));

        for (int i = 0; i < guids.Count; i++)
        {
            var tab = vault.Tabs.FirstOrDefault(t => t.Guid == guids[i]);
            if (tab == null)
            {
                tab = new VaultTab { Guid = guids[i] };
                vault.Tabs.Add(tab);
            }
            var name = i < names.Count ? names[i] : string.Empty;
            tab.Name = name == PersonalBankName ? "Bank" : name;
            tab.Icon = i < icons.Count ? icons[i] : string.Empty;
            tab.IsGuild = guild;
        }

        // banco personal primero, después el cofre de la guild (como en StatisticsAnalysis)
        var ordered = vault.Tabs.Where(t => t.IsGuild != true).Concat(vault.Tabs.Where(t => t.IsGuild == true)).ToList();
        vault.Tabs.Clear();
        vault.Tabs.AddRange(ordered);
        Changed = true;
    }

    /// <summary>
    /// Tipo y mapa del lugar, buscados en todo el texto que manda el juego (partes separadas por "@"). Lo que no aparece queda en
    /// null: no se adivina. El texto crudo también se guarda, para poder ajustar esto si el juego usa otro formato.
    /// </summary>
    private void SetPlace(Vault vault, string raw)
    {
        vault.Raw = raw;
        foreach (var part in raw.Split('@', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Contains("HIDEOUT", StringComparison.OrdinalIgnoreCase)) vault.Kind = "ho";
            else if (part.Contains("ISLAND", StringComparison.OrdinalIgnoreCase)) vault.Kind = "isla";
            else if (!Guid.TryParse(part, out _) && _game.LocationName(part) is string name)
            {
                vault.MapId = part;
                vault.MapName = name;
            }
        }
        if (vault.Kind == null && vault.MapName?.StartsWith("Bank of ", StringComparison.Ordinal) == true) vault.Kind = "ciudad";
    }

    public void OnAttachContainer(Guid tabGuid, IReadOnlyList<long> slotObjectIds, DateTime nowUtc)
    {
        if (tabGuid == Guid.Empty) return;
        var (vault, tab) = Find(tabGuid);
        if (tab == null || vault == null) return; // no es una pestaña de banco (inventario, loot, otro cofre)

        if (tab.PendingSlots == null) tab.Complete = (tab.Items, tab.EstimatedSilver, tab.LastUpdate);
        tab.PendingSlots = slotObjectIds.ToList();
        tab.LastUpdate = nowUtc;
        Changed = true;
        Resolve(vault, tab, nowUtc);
    }

    /// <summary>Completa las pestañas que tenían casilleros sin identificar (los ítems pueden llegar después).</summary>
    public void ResolvePending(DateTime nowUtc)
    {
        foreach (var vault in _vaults)
        {
            foreach (var tab in vault.Tabs.Where(t => t.PendingSlots != null).ToList())
            {
                Resolve(vault, tab, nowUtc);
            }
        }
    }

    private void Resolve(Vault vault, VaultTab tab, DateTime nowUtc)
    {
        var slots = tab.PendingSlots!;
        var items = new List<SlotItem>(slots.Count);
        int missing = 0;
        long silver = 0;
        bool silverKnown = true;
        foreach (var id in slots)
        {
            if (id <= 0) { items.Add(new SlotItem(0, 0)); continue; }
            if (_items.Get(id) is SeenItem s)
            {
                items.Add(new SlotItem(s.ItemIndex, s.Quantity));
                if (s.EstimatedInternal > 0) silver += s.EstimatedInternal * s.Quantity / ItemTracker.InternalFactor;
                else silverKnown = false;
            }
            else
            {
                items.Add(new SlotItem(0, 0));
                missing++;
            }
        }

        tab.Items = items;
        tab.EstimatedSilver = silverKnown && missing == 0 ? silver : (silver > 0 ? silver : null);
        Changed = true;

        if (missing == 0)
        {
            tab.PendingSlots = null;
            tab.Complete = null;
            TabCaptured?.Invoke(vault, tab);
        }
        else if (nowUtc - tab.LastUpdate > GiveUpResolving)
        {
            // a medias no sirve: la web mostraría vacíos los casilleros que no se identificaron
            if (tab.Complete is { } old) (tab.Items, tab.EstimatedSilver, tab.LastUpdate) = old;
            tab.PendingSlots = null;
            tab.Complete = null;
            TabIncomplete?.Invoke(vault, tab, missing);
        }
    }

    private (Vault?, VaultTab?) Find(Guid guid)
    {
        if (_current?.Tabs.FirstOrDefault(t => t.Guid == guid) is VaultTab tab) return (_current, tab);
        foreach (var v in _vaults)
        {
            if (v.Tabs.FirstOrDefault(t => t.Guid == guid) is VaultTab t2) return (v, t2);
        }
        return (null, null);
    }
}
