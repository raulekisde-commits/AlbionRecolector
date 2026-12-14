using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;

namespace AlbionRecolector.Albion;

/// <summary>
/// Recibe los mensajes Photon, saca el código real de Albion (parámetro 252 en eventos, 253 en operaciones)
/// y se los pasa a cada lector. Todo lo que es número de protocolo sale de protocol-map.json.
/// </summary>
public sealed class AlbionDispatcher
{
    private static readonly string[] ItemEvents =
    {
        "NewEquipmentItem", "NewSimpleItem", "NewSiegeBannerItem", "NewFurnitureItem",
        "NewKillTrophyItem", "NewJournalItem", "NewLaborerItem"
    };

    private readonly ProtocolMap _map;
    private readonly HashSet<string> _itemEvents;
    private readonly Func<DateTime> _clock;

    public AlbionDispatcher(ProtocolMap map, ItemTracker items, VaultTracker vaults, PartyTracker party, Func<DateTime>? clock = null, LootTracker? loot = null)
    {
        _map = map;
        Items = items;
        Vaults = vaults;
        Party = party;
        Loot = loot;
        _clock = clock ?? (() => DateTime.UtcNow);
        _itemEvents = new HashSet<string>(ItemEvents.Where(n => SafeEvent(n) != null), StringComparer.Ordinal);
    }

    /// <summary>Se toma antes de leer o cambiar los lectores (la captura corre en otro hilo).</summary>
    public object Sync { get; } = new();

    public ItemTracker Items { get; }
    public VaultTracker Vaults { get; }
    public PartyTracker Party { get; }
    public LootTracker? Loot { get; }

    public event Action<string>? Trace;

    public void OnMessage(PhotonMessage message)
    {
        lock (Sync)
        {
            try
            {
                switch (message.Kind)
                {
                    case PhotonMessageKind.Event:
                        if (Code(message, _map.EventCodeParam) is short ev && _map.EventByCode(ev) is MessageDef def)
                        {
                            HandleEvent(def, message.Parameters);
                        }
                        break;
                    case PhotonMessageKind.Response:
                        if (Code(message, _map.OperationCodeParam) is short op && _map.OperationByCode(op) is MessageDef opDef)
                        {
                            HandleResponse(opDef, message.Parameters);
                        }
                        break;
                }
            }
            catch (Exception e) when (e is InvalidCastException or KeyNotFoundException or ArgumentException or OverflowException)
            {
                Trace?.Invoke($"No se pudo leer {message.Kind} {message.Code}: {e.Message}");
            }
        }
    }

    private static short? Code(PhotonMessage m, byte param) =>
        m.Parameters.TryGetValue(param, out var v) && Params.ToLong(v) is long l && l is >= short.MinValue and <= short.MaxValue ? (short)l : null;

    private MessageDef? SafeEvent(string name)
    {
        try { return _map.Event(name); }
        catch (KeyNotFoundException) { return null; }
    }

    private void HandleResponse(MessageDef def, IReadOnlyDictionary<byte, object?> p)
    {
        switch (def.Name)
        {
            case "Join":
                Party.OnJoin(p.Long(def["objectId"]), p.Guid(def["guid"]), p.String(def["nombre"]));
                Trace?.Invoke($"Personaje: {Party.LocalName}");
                break;
            case "GetCharacterEquipment":
                // al inspeccionar a alguien (o a uno mismo) el servidor manda su equipo completo
                Party.OnInspected(p.Guid(def["guid"]), p.LongList(def["equipo"]), _clock());
                break;
        }
    }

    private void HandleEvent(MessageDef def, IReadOnlyDictionary<byte, object?> p)
    {
        var now = _clock();

        if (_itemEvents.Contains(def.Name))
        {
            int? quality = null;
            if (def.Name == "NewEquipmentItem")
            {
                // en algunos ítems el parámetro de la calidad se corre uno cuando viene el nombre del crafter como texto
                byte key = p.TryGetValue(def["calidad"], out var q) && q is string ? def["calidadSiParam6EsTexto"] : def["calidad"];
                quality = p.Int(key);
            }

            if (p.Long(def["objectId"]) is long objectId)
            {
                Items.OnNewItem(objectId, p.Int(def["item"]) ?? 0, p.Int(def["cantidad"]) ?? 0, p.Long(def["estimado"]) ?? 0, quality, now);
            }
            return;
        }

        switch (def.Name)
        {
            case "BankVaultInfo":
            case "GuildVaultInfo":
                Vaults.OnVaultInfo(
                    p.String(def["lugar"]) ?? string.Empty,
                    p.GuidList(def["guids"]),
                    p.StringList(def["nombres"]),
                    p.StringList(def["iconos"]),
                    guild: def.Name == "GuildVaultInfo");
                break;

            case "AttachItemContainer":
                if (p.Guid(def["pestanaGuid"]) is Guid tab)
                {
                    Vaults.OnAttachContainer(tab, p.LongList(def["casilleros"]), now);
                }
                break;

            case "PartyJoined":
                Party.OnPartyJoined(p.GuidList(def["guids"]), p.StringList(def["nombres"]), now);
                break;
            case "PartyPlayerJoined":
                Party.OnPlayerJoined(p.Guid(def["guid"]), p.String(def["nombre"]), now);
                break;
            case "PartyPlayerLeft":
                Party.OnPlayerLeft(p.Guid(def["guid"]), now);
                break;
            case "PartyDisbanded":
                Party.OnDisbanded(now);
                break;

            case "NewCharacter":
                Party.OnNewCharacter(p.Long(def["objectId"]), p.String(def["nombre"]), p.LongList(def["equipo"]), now);
                Loot?.OnNewCharacter(p.String(def["nombre"]), p.String(def["guild"]), p.String(def["alianza"]));
                break;
            case "OtherGrabbedLoot":
                Loot?.OnLoot(p.String(def["deQuien"]), p.String(def["quien"]), p.Bool(def["esPlata"]), p.Int(def["item"]) ?? 0, p.Int(def["cantidad"]) ?? 0, now);
                break;
            case "CharacterEquipmentChanged":
                Party.OnEquipmentChanged(p.Long(def["objectId"]), p.LongList(def["equipo"]), now);
                break;
        }
    }
}
