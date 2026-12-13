using System.Text.Json;
using AlbionRecolector.Albion;
using AlbionRecolector.Capture;
using AlbionRecolector.Export;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

public class RecolectorTests
{
    private static readonly ProtocolMap Map = ProtocolMap.Load(FindRepoFile("protocol-map.json"));

    private sealed class FakeGame : IGameData
    {
        private readonly Dictionary<int, string> _items = new()
        {
            [100] = "T4_BAG", [200] = "T8_2H_HOLYSTAFF@2", [201] = "T8_HEAD_CLOTH_SET1", [202] = "T5_MOUNT_ARMORED_HORSE",
            [300] = "T6_PLANKS", [301] = "T4_MAIN_SWORD"
        };

        public string? ItemName(int index) => _items.GetValueOrDefault(index);
        public string? LocationName(string clusterIndex) => clusterIndex == "3007" ? "Bank of Martlock" : null;
    }

    private static string FindRepoFile(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, name);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(name);
    }

    private static (AlbionDispatcher d, PhotonPacketParser parser, Func<DateTime> clock, Action<TimeSpan> advance) Setup()
    {
        var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var game = new FakeGame();
        var items = new ItemTracker(game);
        var d = new AlbionDispatcher(Map, items, new VaultTracker(game, items), new PartyTracker(game), () => now);
        return (d, new PhotonPacketParser(d.OnMessage), () => now, t => now += t);
    }

    private static byte[] Ev(string name, Dictionary<string, object?> values, params (byte key, object? value)[] extra)
    {
        var def = Map.Event(name);
        var p = new Dictionary<byte, object?>();
        foreach (var (k, v) in values) p[def[k]] = v;
        foreach (var (k, v) in extra) p[k] = v;
        p[Map.EventCodeParam] = def.Code;
        return PhotonWriter.Event(1, p);
    }

    private static readonly Guid TabA = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid TabB = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static byte[] GuidBytes(params Guid[] g) => g.SelectMany(x => x.ToByteArray()).ToArray();

    [Fact]
    public void ProtocolMap_tiene_todo_lo_que_usa_el_codigo()
    {
        foreach (var e in new[] { "NewCharacter", "NewEquipmentItem", "NewSimpleItem", "CharacterEquipmentChanged", "AttachItemContainer",
                     "PartyJoined", "PartyDisbanded", "PartyPlayerJoined", "PartyPlayerLeft", "BankVaultInfo", "GuildVaultInfo" })
        {
            Assert.Equal(e, Map.Event(e).Name);
        }
        Assert.Equal(2, Map.Operation("Join").Code);
        Assert.Contains(5056, Map.UdpPorts);
    }

    [Fact]
    public void Protocol18_lee_los_tipos_basicos()
    {
        var payload = PhotonWriter.Event(7, new Dictionary<byte, object?>
        {
            [0] = 123456789L, [1] = -42, [2] = "Mañana", [3] = new byte[] { 1, 2, 3 }, [4] = new[] { "a", "b" },
            [5] = new short[] { 1, -2 }, [6] = new object[] { 1, "x" }, [7] = true, [8] = (byte)200, [9] = new long[] { 5, -6 }
        });
        var r = new Protocol18Reader(payload.AsSpan(2));
        var m = r.ReadEvent();
        Assert.Equal(7, m.Code);
        Assert.Equal(123456789L, m.Parameters[0]);
        Assert.Equal(-42, m.Parameters[1]);
        Assert.Equal("Mañana", m.Parameters[2]);
        Assert.Equal(new byte[] { 1, 2, 3 }, m.Parameters[3]);
        Assert.Equal(new[] { "a", "b" }, m.Parameters[4]);
        Assert.Equal(new short[] { 1, -2 }, m.Parameters[5]);
        Assert.Equal(new object?[] { 1, "x" }, m.Parameters[6]);
        Assert.Equal(true, m.Parameters[7]);
        Assert.Equal((byte)200, m.Parameters[8]);
        Assert.Equal(new long[] { 5, -6 }, m.Parameters[9]);
    }

    [Fact]
    public void Pestanas_del_cofre_con_items_y_estimados()
    {
        var (d, parser, _, _) = Setup();
        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            Ev("GuildVaultInfo", new() { ["objectId"] = 6L, ["lugar"] = "6466931c-65a1-4c5d-870b-8724cf2611dc@3007",
                ["guids"] = GuidBytes(TabA, TabB), ["nombres"] = new[] { "Guild Shop 1", "Materiales" }, ["iconos"] = new[] { "ICON_A", "ICON_B" } }),
            // ítems que se ven al abrir la pestaña: estimado en plata x 10000, por unidad
            Ev("NewSimpleItem", new() { ["objectId"] = 501L, ["item"] = 300, ["cantidad"] = 50, ["estimado"] = 1_234_5678L }),
            Ev("NewEquipmentItem", new() { ["objectId"] = 502L, ["item"] = 301, ["cantidad"] = 1, ["estimado"] = 90_000_0000L, ["calidad"] = 3 }),
            Ev("AttachItemContainer", new() { ["objectId"] = 78L, ["pestanaGuid"] = TabA.ToByteArray(), ["casilleros"] = new long[] { 0, 501, 0, 502 } })));

        Assert.Equal(0, parser.Errors);
        var vault = Assert.Single(d.Vaults.Vaults);
        Assert.Equal("3007", vault.ClusterIndex);
        Assert.Equal("Bank of Martlock", vault.Location);
        var a = vault.Tabs[0];
        Assert.Equal("Guild Shop 1", a.Name);
        Assert.True(a.IsGuild);
        Assert.Equal(new[] { new SlotItem(0, 0), new SlotItem(300, 50), new SlotItem(0, 0), new SlotItem(301, 1) }, a.Items);
        Assert.Equal(12345678L * 50 / 10000 + 90000, a.EstimatedSilver);
        Assert.Equal(DateTime.MinValue, vault.Tabs[1].LastUpdate); // la otra pestaña no se abrió

        // estimados: material sin calidad (-1), espada Excepcional (paquete 3 → 2)
        Assert.Equal(1_234_5678L, d.Items.Estimates["T6_PLANKS"][ItemTracker.NoQuality].ValueInternal);
        Assert.Equal(90_000_0000L, d.Items.Estimates["T4_MAIN_SWORD"][2].ValueInternal);
    }

    [Fact]
    public void Calidad_corrida_cuando_viene_el_crafter_como_texto()
    {
        var (d, parser, _, _) = Setup();
        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            Ev("NewEquipmentItem", new() { ["objectId"] = 1L, ["item"] = 301, ["cantidad"] = 1, ["estimado"] = 5_0000L, ["calidad"] = "Crafter", ["calidadSiParam6EsTexto"] = 5 })));
        Assert.Equal(5_0000L, d.Items.Estimates["T4_MAIN_SWORD"][4].ValueInternal);
    }

    [Fact]
    public void Mensaje_fragmentado_se_reensambla()
    {
        var (d, parser, _, _) = Setup();
        var names = Enumerable.Range(1, 30).Select(i => $"Pestaña número {i} con nombre largo").ToArray();
        var guids = Enumerable.Range(1, 30).Select(_ => Guid.NewGuid()).ToArray();
        var msg = Ev("BankVaultInfo", new() { ["objectId"] = 1L, ["lugar"] = "abc@3007", ["guids"] = GuidBytes(guids), ["nombres"] = names, ["iconos"] = names });
        var frags = PhotonWriter.Fragmented(msg, 300);
        Assert.True(frags.Count > 2);
        // llegan desordenados y con un repetido
        foreach (var f in frags.AsEnumerable().Reverse().Append(frags[0])) parser.ReceiveUdpPayload(f);
        Assert.Equal(0, parser.Errors);
        Assert.Equal(30, d.Vaults.Vaults[0].Tabs.Count);
        Assert.Equal(names[29], d.Vaults.Vaults[0].Tabs[29].Name);
    }

    [Fact]
    public void Party_con_equipo()
    {
        var (d, parser, _, _) = Setup();
        var me = Guid.NewGuid();
        var friend = Guid.NewGuid();
        var join = Map.Operation("Join");
        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            PhotonWriter.Response(1, new() { [join["objectId"]] = 10L, [join["guid"]] = me.ToByteArray(), [join["nombre"]] = "Wuju", [Map.OperationCodeParam] = join.Code }),
            Ev("PartyJoined", new() { ["guids"] = GuidBytes(me, friend), ["nombres"] = new[] { "Wuju", "Bruno" } }),
            Ev("NewCharacter", new() { ["objectId"] = 20L, ["nombre"] = "Bruno", ["guid"] = friend.ToByteArray(), ["equipo"] = new short[] { 200, 0, 201, 0, 0, 100, 0, 202, 0, 0 } }),
            Ev("CharacterEquipmentChanged", new() { ["objectId"] = 10L, ["equipo"] = new int[] { 301, 0, 0, 0, 0, 0, 0, 0, 0, 0 } })));

        var players = d.Party.Snapshot();
        Assert.Equal(new[] { "Bruno", "Wuju" }, players.Select(p => p.Name));
        Assert.Equal("T8_2H_HOLYSTAFF@2", players[0].Equipment!["mainHand"]);
        Assert.Equal("T8_HEAD_CLOTH_SET1", players[0].Equipment!["head"]);
        Assert.Equal("T5_MOUNT_ARMORED_HORSE", players[0].Equipment!["mount"]);
        Assert.False(players[0].Equipment!.ContainsKey("bag")); // la bolsa no va (igual que Smogg SA)
        Assert.Equal("T4_MAIN_SWORD", players[1].Equipment!["mainHand"]);

        parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("PartyPlayerLeft", new() { ["guid"] = friend.ToByteArray() })));
        Assert.Equal(new[] { "Wuju" }, d.Party.MemberNames);
        parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("PartyPlayerJoined", new() { ["guid"] = friend.ToByteArray(), ["nombre"] = "Bruno" })));
        Assert.Equal(2, d.Party.MemberNames.Count);
        parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("PartyDisbanded", new())));
        Assert.Empty(d.Party.MemberNames);
    }

    [Fact]
    public void Equipo_propio_al_inspeccionarse()
    {
        var (d, parser, _, _) = Setup();
        var me = Guid.NewGuid();
        var join = Map.Operation("Join");
        var inspect = Map.Operation("GetCharacterEquipment");
        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            PhotonWriter.Response(1, new() { [join["objectId"]] = 10L, [join["guid"]] = me.ToByteArray(), [join["nombre"]] = "Wujumecanicas", [Map.OperationCodeParam] = join.Code }),
            Ev("PartyJoined", new() { ["guids"] = GuidBytes(me), ["nombres"] = new[] { "Wujumecanicas" } })));
        Assert.Null(d.Party.Snapshot()[0].Equipment);

        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            PhotonWriter.Response(1, new() { [inspect["guid"]] = me.ToByteArray(), [inspect["equipo"]] = new short[] { 200, 0, 201, 0, 0, 0, 0, 202, 0, 0 }, [Map.OperationCodeParam] = inspect.Code })));
        var eq = d.Party.Snapshot()[0].Equipment!;
        Assert.Equal("T8_2H_HOLYSTAFF@2", eq["mainHand"]);
        Assert.Equal("T5_MOUNT_ARMORED_HORSE", eq["mount"]);
    }

    [Fact]
    public void Archivos_con_el_formato_que_lee_la_web()
    {
        var (d, parser, _, _) = Setup();
        var dir = Path.Combine(Path.GetTempPath(), "smogg-test-" + Guid.NewGuid());
        try
        {
            var me = Guid.NewGuid();
            parser.ReceiveUdpPayload(PhotonWriter.Packet(
                Ev("BankVaultInfo", new() { ["objectId"] = 6L, ["lugar"] = "x@3007", ["guids"] = GuidBytes(TabA), ["nombres"] = new[] { "@BUILDINGS_T1_BANK" }, ["iconos"] = new[] { "" } }),
                Ev("NewSimpleItem", new() { ["objectId"] = 501L, ["item"] = 300, ["cantidad"] = 7, ["estimado"] = 2_0000L }),
                Ev("AttachItemContainer", new() { ["pestanaGuid"] = TabA.ToByteArray(), ["casilleros"] = new long[] { 501 } }),
                Ev("PartyJoined", new() { ["guids"] = GuidBytes(me), ["nombres"] = new[] { "Wuju" } })));

            var folder = new SmoggFolder(dir);
            var written = new SmoggExporter(d, folder, _ => { }).Flush();
            Assert.Equal(new[] { "Vaults.json", "EstimatedMarketValues.json", "Party.json" }, written);
            Assert.Empty(new SmoggExporter(d, folder, _ => { }).Flush()); // sin cambios no se reescribe

            // mismas claves que usan sa-import.js (saKind, saOpenVaults, saImportEmv) y cta.js (ctParseParty)
            using var vaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "Vaults.json")));
            var v = vaults.RootElement[0];
            Assert.Equal("Bank of Martlock", v.GetProperty("Location").GetString());
            var c = v.GetProperty("VaultContainer")[0];
            Assert.Equal("Bank", c.GetProperty("Name").GetString());
            Assert.Equal(TabA, c.GetProperty("Guid").GetGuid());
            Assert.Equal(2026, c.GetProperty("LastUpdate").GetDateTime().Year);
            Assert.Equal(300, c.GetProperty("Items")[0].GetProperty("I").GetInt32());
            Assert.Equal(7, c.GetProperty("Items")[0].GetProperty("Q").GetInt32());

            using var est = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "EstimatedMarketValues.json")));
            var e = est.RootElement[0];
            Assert.Equal("T6_PLANKS", e.GetProperty("Name").GetString());
            var ev = e.GetProperty("EstValues")[0];
            Assert.Equal(2_0000L, ev.GetProperty("MV").GetInt64());
            Assert.Equal(-1, ev.GetProperty("Q").GetInt32());
            Assert.Equal(new DateTime(2026, 12, 13, 10, 0, 0).Ticks, ev.GetProperty("TS").GetInt64());

            using var party = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "Party.json")));
            Assert.Equal("2026-12-13T10:00:00Z", party.RootElement.GetProperty("at").GetString());
            Assert.Equal("Wuju", party.RootElement.GetProperty("members")[0].GetString());
            Assert.Equal("Wuju", party.RootElement.GetProperty("players")[0].GetProperty("name").GetString());
            Assert.Equal("AlbionRecolector", party.RootElement.GetProperty("by").GetString());

            // al volver a abrir el programa se conserva lo guardado
            var game = new FakeGame();
            var items2 = new ItemTracker(game);
            var vaults2 = new VaultTracker(game, items2);
            folder.LoadInto(items2, vaults2, _ => { });
            Assert.Equal(2_0000L, items2.Estimates["T6_PLANKS"][-1].ValueInternal);
            Assert.Equal(new SlotItem(300, 7), vaults2.Vaults[0].Tabs[0].Items[0]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Party_vacia_no_pisa_la_ultima_capturada()
    {
        var (d, parser, _, _) = Setup();
        var dir = Path.Combine(Path.GetTempPath(), "smogg-test-" + Guid.NewGuid());
        try
        {
            var folder = new SmoggFolder(dir);
            parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("PartyJoined", new() { ["guids"] = GuidBytes(Guid.NewGuid()), ["nombres"] = new[] { "Wuju" } })));
            new SmoggExporter(d, folder, _ => { }).Flush();
            parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("PartyDisbanded", new())));
            Assert.Empty(new SmoggExporter(d, folder, _ => { }).Flush());
            Assert.Contains("Wuju", File.ReadAllText(Path.Combine(dir, "Party.json")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Pestana_se_completa_si_los_items_llegan_despues()
    {
        var (d, parser, clock, advance) = Setup();
        parser.ReceiveUdpPayload(PhotonWriter.Packet(
            Ev("BankVaultInfo", new() { ["lugar"] = "x@3007", ["guids"] = GuidBytes(TabA), ["nombres"] = new[] { "A" }, ["iconos"] = new[] { "" } }),
            Ev("AttachItemContainer", new() { ["pestanaGuid"] = TabA.ToByteArray(), ["casilleros"] = new long[] { 900 } })));
        Assert.Equal(new SlotItem(0, 0), d.Vaults.Vaults[0].Tabs[0].Items[0]);

        parser.ReceiveUdpPayload(PhotonWriter.Packet(Ev("NewSimpleItem", new() { ["objectId"] = 900L, ["item"] = 300, ["cantidad"] = 3, ["estimado"] = 1L })));
        advance(TimeSpan.FromSeconds(1));
        d.Vaults.ResolvePending(clock());
        Assert.Equal(new SlotItem(300, 3), d.Vaults.Vaults[0].Tabs[0].Items[0]);
    }

    [Fact]
    public void Extrae_udp_de_un_frame_ethernet()
    {
        var udpPayload = new byte[] { 9, 8, 7 };
        var frame = new List<byte>();
        frame.AddRange(new byte[12]);
        frame.AddRange(new byte[] { 0x08, 0x00 });                      // IPv4
        var ip = new byte[20];
        ip[0] = 0x45; ip[2] = 0; ip[3] = (byte)(20 + 8 + udpPayload.Length); ip[9] = 17;
        frame.AddRange(ip);
        frame.AddRange(new byte[] { 0x13, 0xC0, 0xC3, 0x50, 0, (byte)(8 + udpPayload.Length), 0, 0 }); // 5056 → 50000
        frame.AddRange(udpPayload);

        Assert.True(UdpExtractor.TryGetUdp(UdpExtractor.LinkEthernet, frame.ToArray(), out var udp));
        Assert.Equal(5056, udp.SourcePort);
        Assert.Equal(50000, udp.DestinationPort);
        Assert.Equal(udpPayload, udp.Payload.ToArray());
    }

    [Fact]
    public void GameData_lee_items_txt_y_world_txt()
    {
        var items = GameData.ParseItems("   1: UNIQUE_HIDEOUT     : Hideout Construction Kit\n   2: T3_2H_TOOL_TRACKING   : Journeyman's Tracking Toolkit\n");
        Assert.Equal("T3_2H_TOOL_TRACKING", items[2]);
        var world = GameData.ParseWorld("3007: Bank of Martlock          \n0000: Thetford\n");
        Assert.Equal("Bank of Martlock", world["3007"]);
    }
}
