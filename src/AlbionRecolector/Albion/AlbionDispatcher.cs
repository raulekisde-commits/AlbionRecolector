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

    public AlbionDispatcher(ProtocolMap map, ItemTracker items, VaultTracker vaults, PartyTracker party, Func<DateTime>? clock = null, SiphonedTracker? siphoned = null, LootTracker? loot = null, GuildTracker? guild = null)
    {
        Guild = guild ?? new GuildTracker();
        _map = map;
        Items = items;
        Vaults = vaults;
        Party = party;
        Loot = loot;
        Siphoned = siphoned ?? new SiphonedTracker(map.Constants.GetValueOrDefault("pestanaEnergiaSifonada", -1));
        _clock = clock ?? (() => DateTime.UtcNow);
        _itemEvents = new HashSet<string>(ItemEvents.Where(n => SafeEvent(n) != null), StringComparer.Ordinal);
    }

    /// <summary>Se toma antes de leer o cambiar los lectores (la captura corre en otro hilo).</summary>
    public object Sync { get; } = new();

    public ItemTracker Items { get; }
    public VaultTracker Vaults { get; }
    public PartyTracker Party { get; }
    public SiphonedTracker Siphoned { get; }
    public LootTracker? Loot { get; }
    public GuildTracker Guild { get; }

    public event Action<string>? Trace;

    // ---- ¿los códigos siguen siendo los de este parche? ----
    // De los eventos conocidos se mira si traen lo que tienen que traer (un nombre, un ítem que existe). Si después de un parche
    // los códigos se corrieron, casi nada coincide.
    private const int EventsWithoutAnyRead = 3000;
    private const int MinWrong = 50;

    public int Events { get; private set; }
    public int ReadOk { get; private set; }
    public int ReadWrong { get; private set; }

    /// <summary>true si parece que un parche de Albion cambió los códigos: llega tráfico y no se entiende, o lo que se lee no tiene sentido.</summary>
    public bool LooksOutdated => (ReadOk == 0 && Events >= EventsWithoutAnyRead) || (ReadWrong >= MinWrong && ReadWrong > ReadOk);

    private void Check(bool ok)
    {
        if (ok) ReadOk++; else ReadWrong++;
        if (ReadOk + ReadWrong >= 2000) { ReadOk /= 2; ReadWrong /= 2; } // pesa más lo reciente
    }

    public void OnMessage(PhotonMessage message)
    {
        lock (Sync)
        {
            try
            {
                switch (message.Kind)
                {
                    case PhotonMessageKind.Event:
                        Events++;
                        if (Code(message, _map.EventCodeParam) is short ev && _map.EventByCode(ev) is MessageDef def)
                        {
                            HandleEvent(def, message.Parameters);
                        }
                        break;
                    case PhotonMessageKind.Request:
                        // solo se escucha qué pestaña del log de la guild abrió el jugador (nunca se toca el paquete)
                        if (Code(message, _map.OperationCodeParam) is short req && _map.OperationByCode(req) is { } reqDef && IsGuildLog(reqDef))
                        {
                            Siphoned.OnRequest(message.Parameters.Int(reqDef["pestana"]));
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

    private static bool IsGuildLog(MessageDef def) => def.Name.StartsWith("GetGuildAccountLogs", StringComparison.Ordinal);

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
                Items.ForgetObjects();
                Party.OnJoin(p.Long(def["objectId"]), p.Guid(def["guid"]), p.String(def["nombre"]));
                Trace?.Invoke($"Personaje: {Party.LocalName}");
                break;
            case "GetCharacterEquipment":
                // al inspeccionar a alguien (o a uno mismo) el servidor manda su equipo completo
                Party.OnInspected(p.Guid(def["guid"]), p.LongList(def["equipo"]), _clock());
                break;
            case "GetGuildAccountLogs":
            case "GetGuildAccountLogsLargeAmount":   // el log de 7 días (el de 24 hs es el otro); mismo formato que el de 24 hs
                var users = p.StringList(def["usuarios"]);
                var added = Siphoned.OnLogs(users, p.LongList(def["cantidades"]), p.LongList(def["fechas"]), Guild.Guild, _clock());
                if (added is int n) Trace?.Invoke($"{def.Name} (energía sifonada): {users.Count} filas, {n} nuevas.");
                else Trace?.Invoke($"{def.Name}: se ignora (pestaña {Siphoned.CurrentTab?.ToString() ?? "desconocida"}, listas {users.Count}/{p.LongList(def["cantidades"]).Count}/{p.LongList(def["fechas"]).Count}; " +
                                   $"parámetros: {string.Join(", ", p.Select(kv => $"{kv.Key}={kv.Value?.GetType().Name ?? "null"}"))}).");
                break;
        }
    }

    private void HandleEvent(MessageDef def, IReadOnlyDictionary<byte, object?> p)
    {
        var now = _clock();

        if (_itemEvents.Contains(def.Name))
        {
            Check(p.Int(def["item"]) is int known && known > 0 && Items.IsKnown(known));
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

            case "GuildInfo":
                // la versión larga (al entrar con el personaje) trae la lista; la corta, cada pocos segundos, solo la guild
                Guild.OnGuildInfo(p.String(def["guild"]), p.StringList(def["nombres"]), p.BoolList(def["conectados"]), now);
                break;
            case "GuildMemberUpdated":
                Check(!string.IsNullOrWhiteSpace(p.String(def["nombre"])));
                Guild.OnMemberUpdated(p.String(def["nombre"]), p.Bool(def["conectado"]),
                    p.Long(def["hora"]) is long t && t > 0 && t < DateTime.MaxValue.Ticks ? new DateTime(t, DateTimeKind.Utc) : null, now);
                break;

            case "NewCharacter":
                Check(!string.IsNullOrWhiteSpace(p.String(def["nombre"])));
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
