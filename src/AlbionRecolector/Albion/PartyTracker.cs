namespace AlbionRecolector.Albion;

/// <summary>Un integrante de la party con el equipo que se le vio (nombres únicos de Albion; null = no se le vio).</summary>
public sealed record PartyPlayer(string Name, IReadOnlyDictionary<string, string>? Equipment);

/// <summary>
/// La party actual, como la pestaña Party de StatisticsAnalysis: quién está (PartyJoined / PartyPlayerJoined /
/// PartyPlayerLeft / PartyDisbanded) y qué tiene puesto cada uno (NewCharacter al verlo cerca,
/// CharacterEquipmentChanged cuando se cambia algo y GetCharacterEquipment al inspeccionarlo).
/// Lo propio: el servidor no lo manda al entrar; llega al cambiarse una pieza (con el id de objeto del Join)
/// o al inspeccionarse uno mismo. Lo mismo pasa en StatisticsAnalysis.
/// </summary>
public sealed class PartyTracker
{
    // posición de cada ranura en el arreglo de equipo del paquete → nombre que usa Party.json en la web
    private static readonly (int Slot, string Key)[] Slots =
    {
        (0, "mainHand"), (1, "offHand"), (2, "head"), (3, "chest"), (4, "shoes"), (6, "cape"), (7, "mount")
    };

    private readonly IGameData _game;
    private readonly List<(Guid Guid, string Name)> _members = new();
    private readonly Dictionary<long, string> _nameByObjectId = new();
    private readonly Dictionary<string, int[]> _equipmentByName = new(StringComparer.OrdinalIgnoreCase);

    public PartyTracker(IGameData game)
    {
        _game = game;
    }

    public bool Changed { get; set; }

    public DateTime LastChangeUtc { get; private set; }

    public string? LocalName { get; private set; }

    public Guid? LocalGuid { get; private set; }

    /// <summary>
    /// true si alguien salió de la party sin saber todavía cuál es el personaje propio (programa abierto con el personaje ya
    /// adentro): puede haber sido uno mismo, así que la lista no se manda hasta saberlo.
    /// </summary>
    public bool Uncertain { get; private set; }

    public IReadOnlyList<string> MemberNames => _members.Select(m => m.Name).ToList();

    public void OnJoin(long? objectId, Guid? guid, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        LocalName = name;
        LocalGuid = guid;
        if (objectId is long id) _nameByObjectId[id] = name;
        if (Uncertain && guid is Guid me)
        {
            Uncertain = false;
            if (_members.All(m => m.Guid != me)) _members.Clear(); // el que había salido era uno mismo
            Changed = true;
        }
    }

    public void OnPartyJoined(IReadOnlyList<Guid> guids, IReadOnlyList<string> names, DateTime nowUtc)
    {
        _members.Clear();
        Uncertain = false;
        for (int i = 0; i < Math.Min(guids.Count, names.Count); i++)
        {
            if (guids[i] != Guid.Empty && !string.IsNullOrWhiteSpace(names[i])) _members.Add((guids[i], names[i]));
        }
        Touch(nowUtc);
    }

    public void OnPlayerJoined(Guid? guid, string? name, DateTime nowUtc)
    {
        if (guid is not Guid g || g == Guid.Empty || string.IsNullOrWhiteSpace(name)) return;
        _members.RemoveAll(m => m.Guid == g);
        _members.Add((g, name));
        Touch(nowUtc);
    }

    public void OnPlayerLeft(Guid? guid, DateTime nowUtc)
    {
        if (guid is not Guid g) return;
        if (LocalGuid == g)
        {
            _members.Clear(); // me fui yo: ya no hay party
        }
        else
        {
            if (_members.RemoveAll(m => m.Guid == g) > 0 && LocalGuid == null) Uncertain = true;
        }
        Touch(nowUtc);
    }

    public void OnDisbanded(DateTime nowUtc)
    {
        _members.Clear();
        Uncertain = false;
        Touch(nowUtc);
    }

    public void OnNewCharacter(long? objectId, string? name, IReadOnlyList<long> equipment, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (objectId is long id) _nameByObjectId[id] = name;
        SetEquipment(name, equipment, nowUtc);
    }

    /// <summary>Equipo que llega al inspeccionar a un jugador (identificado por guid).</summary>
    public void OnInspected(Guid? guid, IReadOnlyList<long> equipment, DateTime nowUtc)
    {
        if (guid is not Guid g || g == Guid.Empty) return;
        var name = LocalGuid == g ? LocalName : _members.FirstOrDefault(m => m.Guid == g).Name;
        if (!string.IsNullOrWhiteSpace(name)) SetEquipment(name, equipment, nowUtc);
    }

    public void OnEquipmentChanged(long? objectId, IReadOnlyList<long> equipment, DateTime nowUtc)
    {
        if (objectId is long id && _nameByObjectId.TryGetValue(id, out var name)) SetEquipment(name, equipment, nowUtc);
    }

    private void SetEquipment(string name, IReadOnlyList<long> equipment, DateTime nowUtc)
    {
        if (equipment.Count == 0) return;
        var eq = equipment.Select(x => (int)x).ToArray();
        if (_equipmentByName.TryGetValue(name, out var old) && old.SequenceEqual(eq)) return;
        _equipmentByName[name] = eq;
        if (IsMember(name)) Touch(nowUtc);
    }

    private bool IsMember(string name) => _members.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    private void Touch(DateTime nowUtc)
    {
        Changed = true;
        LastChangeUtc = nowUtc;
    }

    public IReadOnlyList<PartyPlayer> Snapshot()
    {
        return _members
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(n => new PartyPlayer(n, EquipmentOf(n)))
            .ToList();
    }

    private IReadOnlyDictionary<string, string>? EquipmentOf(string name)
    {
        if (!_equipmentByName.TryGetValue(name, out var eq)) return null;
        var result = new Dictionary<string, string>();
        foreach (var (slot, key) in Slots)
        {
            if (slot < eq.Length && eq[slot] > 0 && _game.ItemName(eq[slot]) is string unique) result[key] = unique;
        }
        return result.Count > 0 ? result : null;
    }
}
