using AlbionRecolector.Albion;
using AlbionRecolector.Cloud;
using AlbionRecolector.Export;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;
using Xunit;

namespace AlbionRecolector.Tests;

/// <summary>Los casos que encontró la auditoría del 2026-12-22 (el código entre paréntesis es el del informe).</summary>
public class AuditoriaTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 20, 0, 0, DateTimeKind.Utc);
    private static readonly ProtocolMap Map = ProtocolMap.LoadEmbedded();

    private sealed class Game : IGameData
    {
        public string? ItemName(int i) => i < 1000 ? "T4_ITEM" + i : null;
        public string? LocationName(string c) => null;
        public bool HasItems => true;
    }

    private sealed class Rig
    {
        public DateTime Now = T0;
        public readonly AlbionDispatcher D;
        public readonly PhotonPacketParser Parser;
        public LootTracker Loot => D.Loot!;
        private int _seq = 100;

        public Rig()
        {
            var g = new Game();
            var items = new ItemTracker(g);
            D = new AlbionDispatcher(Map, items, new VaultTracker(g, items), new PartyTracker(g), () => Now, loot: new LootTracker(g, "West"));
            Parser = new PhotonPacketParser(D.OnMessage);
        }

        /// <summary>Un paquete con número de secuencia propio, como los de verdad.</summary>
        public byte[] Packet(string ev, Dictionary<string, object?> values)
        {
            var def = Map.Event(ev);
            var p = values.ToDictionary(kv => def[kv.Key], kv => kv.Value);
            p[Map.EventCodeParam] = def.Code;
            var pkt = PhotonWriter.Packet(PhotonWriter.Event(1, p));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(pkt.AsSpan(12 + 8), _seq++);
            return pkt;
        }

        public byte[] LootPacket(int item = 5) =>
            Packet("OtherGrabbedLoot", new() { ["deQuien"] = "x", ["quien"] = "y", ["esPlata"] = false, ["item"] = item, ["cantidad"] = 1 });
    }

    private sealed class Api : ISmoggApi
    {
        public ActiveCta Active = new(ActiveCta.Running, "g", 1, T0.AddMinutes(-30));
        public string? LootReason, PartyReason, PartyError, LootError;
        public bool Offline;
        public int Asks, PartyTries, Presence;
        public readonly List<(long Run, LootLine Line)> Loot = new();
        public Task RegisterAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ActiveCta> ActiveCtaAsync(CancellationToken ct)
        {
            Asks++;
            return Offline ? throw new HttpRequestException("sin red") : Task.FromResult(Active);
        }
        public Task<(int Accepted, string? Reason)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("sin red");
            if (LootError != null) throw new HttpRequestException(LootError);
            if (LootReason != null) return Task.FromResult((0, (string?)LootReason));
            Loot.AddRange(lines.Select(l => (cta.RunId, l)));
            return Task.FromResult((lines.Count, (string?)null));
        }
        public Task<string?> PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct)
        {
            PartyTries++;
            return PartyError != null ? throw new HttpRequestException(PartyError) : Task.FromResult(PartyReason);
        }
        public Task<(int Accepted, string? Reason)> PushPresenceAsync(ActiveCta cta, string guild, bool full, IReadOnlyList<PresenceChange> rows, CancellationToken ct)
        {
            Presence += rows.Count;
            return Task.FromResult((rows.Count, (string?)null));
        }
    }

    private static async Task Run(Rig r, CtaSync s, TimeSpan time)
    {
        for (var end = r.Now + time; r.Now < end; r.Now = r.Now.AddSeconds(3)) await s.TickAsync(default);
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "smogg-aud-" + Guid.NewGuid());

    // ---------- loot del CTA ----------

    [Fact]
    public void A1_el_loot_sin_mandar_se_guarda_y_vuelve_al_abrir()
    {
        var dir = TempDir();
        try
        {
            var r = new Rig();
            var file = new LootFile(dir, r.D, _ => { });
            Assert.Equal(0, file.Load(r.Now));
            r.Loot.OnLoot("a", "viejo", false, 5, 1, T0.AddDays(-4));
            r.Loot.OnLoot("a", "b", false, 5, 1, T0);
            file.Flush();
            r.Loot.OnLoot("a", "c", false, 6, 2, T0.AddSeconds(1));
            file.Flush();
            file.Flush();                                                      // nada nuevo: no repite
            File.AppendAllText(Path.Combine(dir, LootFile.FileName), "{\"N\":12,\"Tim");   // corte a mitad de una línea

            var r2 = new Rig();
            Assert.Equal(2, new LootFile(dir, r2.D, _ => { }).Load(T0.AddMinutes(1)));    // lo de hace 4 días ya no sirve
            Assert.Equal(r.Loot.Pending(0, T0), r2.Loot.Pending(0, T0));
            r2.Loot.OnLoot("a", "d", false, 5, 1, T0);                         // mismo instante: el número sigue, no se repite
            Assert.Equal(3, r2.Loot.Pending(0, T0).Select(l => l.N).Distinct().Count());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A1_al_cerrar_manda_lo_que_falta_sin_esperar_12_minutos()
    {
        var r = new Rig(); var api = new Api(); var s = new CtaSync(r.D, api, _ => { }, () => r.Now);
        await s.TickAsync(default);
        r.Loot.OnLoot("a", "b", false, 5, 1, r.Now);
        await s.FinishAsync(default);
        Assert.Single(api.Loot);
        await s.FinishAsync(default);
        Assert.Single(api.Loot);

        api.Offline = true;                                                    // sin red no revienta
        r.Loot.OnLoot("a", "b", false, 5, 1, r.Now);
        await s.FinishAsync(default);
    }

    [Fact]
    public async Task A1_si_la_web_no_toma_el_ultimo_envio_lo_reintenta()
    {
        var r = new Rig(); var api = new Api { LootReason = "falta aprobar" }; var logs = new List<string>();
        var s = new CtaSync(r.D, api, logs.Add, () => r.Now);
        r.Loot.OnLoot("a", "b", false, 5, 1, r.Now);
        await s.TickAsync(default);
        api.Active = api.Active with { Phase = ActiveCta.Ended };
        await Run(r, s, TimeSpan.FromMinutes(20));
        Assert.Empty(api.Loot);
        Assert.Single(logs, l => l.Contains("falta aprobar"));
        api.LootReason = null;
        await Run(r, s, TimeSpan.FromMinutes(12));
        Assert.Single(api.Loot);
    }

    [Fact]
    public async Task B1_una_party_rechazada_no_frena_el_loot_ni_los_conectados()
    {
        var r = new Rig(); var api = new Api { PartyError = "hora inválida" }; var logs = new List<string>();
        var s = new CtaSync(r.D, api, logs.Add, () => r.Now);
        r.D.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "W" }, T0);
        r.D.Guild.OnGuildInfo("Smogg", new[] { "W" }, new[] { true }, T0);
        r.Loot.OnLoot("a", "b", false, 5, 1, T0);
        await Run(r, s, TimeSpan.FromMinutes(30));
        Assert.Single(api.Loot);
        Assert.Equal(1, api.Presence);
        Assert.InRange(api.PartyTries, 3, 8);                                  // antes: 600
        Assert.Single(logs, l => l.Contains("hora inválida"));
        Assert.Single(logs, CtaSync.CtaStartedMessage);
    }

    [Fact]
    public async Task B1_sin_red_espera_cada_vez_mas_y_avisa_una_vez()
    {
        var r = new Rig(); var api = new Api { Offline = true }; var logs = new List<string>();
        var s = new CtaSync(r.D, api, logs.Add, () => r.Now);
        await Run(r, s, TimeSpan.FromMinutes(30));
        Assert.InRange(api.Asks, 5, 15);
        Assert.Single(logs);
        api.Offline = false;
        await Run(r, s, TimeSpan.FromMinutes(6));
        Assert.True(s.Running);
    }

    [Fact]
    public async Task A2_si_la_web_pasa_a_otro_CTA_lo_pendiente_va_al_anterior()
    {
        var r = new Rig(); var api = new Api(); var s = new CtaSync(r.D, api, _ => { }, () => r.Now);
        await s.TickAsync(default);
        r.Loot.OnLoot("a", "del 1", false, 5, 1, r.Now);
        r.Now = T0.AddMinutes(2);
        api.Active = new ActiveCta(ActiveCta.Running, "g", 2, T0.AddMinutes(1));
        api.LootError = "ocupada";
        await s.TickAsync(default);
        api.LootError = null;
        r.Now = T0.AddMinutes(4);
        r.Loot.OnLoot("a", "del 2", false, 5, 1, r.Now);
        await s.TickAsync(default);
        Assert.Equal("del 1", Assert.Single(api.Loot, l => l.Run == 1).Line.ByName);
        await Run(r, s, TimeSpan.FromMinutes(12));
        Assert.Contains(api.Loot, l => l.Run == 2 && l.Line.ByName == "del 2");
    }

    [Fact]
    public async Task C3_pasado_el_maximo_de_la_web_no_insiste_y_el_tope_propio_descarta_lo_viejo()
    {
        var r = new Rig(); var api = new Api { LootError = "f: demasiadas líneas para este CTA (HTTP 400)" }; var logs = new List<string>();
        var s = new CtaSync(r.D, api, logs.Add, () => r.Now);
        for (int i = 0; i < LootTracker.MaxLines + 1; i++) r.Loot.OnLoot("a", "b" + i, false, 5, 1, T0);
        Assert.Equal(1000, r.Loot.Dropped);
        Assert.Equal("b" + LootTracker.MaxLines, r.Loot.Pending(0, DateTime.MinValue)[^1].ByName);
        await Run(r, s, TimeSpan.FromMinutes(40));
        Assert.Single(logs, l => l.Contains("máximo de líneas"));
    }

    // ---------- energía sifonada ----------

    [Fact]
    public void A3_la_misma_fila_sin_guild_y_con_guild_es_una_sola()
    {
        var t = new SiphonedTracker(2);
        t.OnRequest(2);
        void Log(string? guild) => t.OnLogs(new[] { "W" }, new long[] { 50_0000 }, new[] { T0.Ticks }, guild);
        Log(null);
        t.Changed = false;
        Log("Smogg");
        Assert.True(t.Changed);
        Assert.Equal("Smogg", Assert.Single(t.Entries).Guild);
        Log(null);                                                             // y al revés tampoco suma
        Assert.Single(t.Entries);
        Log("Smogged");                                                        // la otra guild sí es otro movimiento
        Assert.Equal(2, t.Entries.Count);

        // un archivo que ya tenía las dos se limpia al cargarlo
        var t2 = new SiphonedTracker(2);
        t2.Restore(new[] { new SiphonedEntry(T0.Ticks, "W", 50), new SiphonedEntry(T0.Ticks, "w", 50, "Smogg") });
        Assert.Single(t2.Entries);
        Assert.True(t2.Changed);
    }

    // ---------- parche de Albion ----------

    [Fact]
    public async Task A5_avisa_si_no_se_reconoce_nada_y_no_manda_estimados()
    {
        var r = new Rig();
        for (int i = 0; i < 3000; i++) r.D.OnMessage(new PhotonMessage(PhotonMessageKind.Event, 1, 0, new() { [Map.EventCodeParam] = (short)9999 }));
        Assert.True(r.D.LooksOutdated);

        var r2 = new Rig();
        r2.Parser.ReceiveUdpPayload(r2.Packet("NewCharacter", new() { ["objectId"] = 1L, ["nombre"] = "W" }));
        for (int i = 0; i < 3000; i++) r2.D.OnMessage(new PhotonMessage(PhotonMessageKind.Event, 1, 0, new() { [Map.EventCodeParam] = (short)9999 }));
        Assert.False(r2.D.LooksOutdated);                                      // algo se entiende: normal

        // códigos corridos: lo que llega como ítem no es un ítem que exista
        for (int i = 0; i < 60; i++) r2.Parser.ReceiveUdpPayload(r2.Packet("NewSimpleItem", new() { ["objectId"] = (long)i, ["item"] = 90_000 + i, ["cantidad"] = 1, ["estimado"] = 5L }));
        Assert.True(r2.D.LooksOutdated);
        r2.D.Items.SetEstimate("T4_BAG", 1, new Estimate(5, T0));
        var sink = new Sink();
        await new CloudExporter(r2.D, sink, _ => { }, () => T0).FlushAsync(default);
        Assert.Empty(sink.Payloads);
    }

    // ---------- pestañas ----------

    private static readonly Guid Tab = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static (ItemTracker items, VaultTracker vaults) Vaults()
    {
        var g = new Game();
        var items = new ItemTracker(g);
        return (items, new VaultTracker(g, items));
    }

    private static void OpenGuild(VaultTracker v) => v.OnVaultInfo("a@3007", new[] { Tab }, new[] { "Cofre" }, new[] { "" }, guild: true);
    private static void OpenBank(VaultTracker v) => v.OnVaultInfo("a@3007", new[] { Guid.NewGuid() }, new[] { "Banco" }, new[] { "" }, guild: false);

    [Fact]
    public void B3_abrir_el_banco_no_borra_las_pestanas_del_cofre_cargadas_del_disco()
    {
        var dir = TempDir();
        try
        {
            var (items, v) = Vaults();
            OpenGuild(v);
            items.OnNewItem(1, 5, 7, 0, null, T0);
            v.OnAttachContainer(Tab, new long[] { 1 }, T0);
            var folder = new SmoggFolder(dir);
            foreach (var conTipo in new[] { true, false })
            {
                if (!conTipo) v.Vaults[0].Tabs[0].IsGuild = null;             // archivo de una versión anterior
                folder.Write(SmoggFolder.VaultsFile, SmoggFolder.ToDto(v.Vaults));
                var (items2, v2) = Vaults();
                folder.LoadInto(items2, v2, _ => { });
                OpenBank(v2);
                Assert.Contains(v2.Vaults[0].Tabs, t => t.Guid == Tab && t.Items.Count == 1);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void B4_una_pestana_a_medias_no_reemplaza_a_la_completa()
    {
        var (items, v) = Vaults();
        int missing = 0;
        v.TabIncomplete += (_, _, n) => missing = n;
        OpenGuild(v);
        items.OnNewItem(1, 5, 7, 0, null, T0);
        v.OnAttachContainer(Tab, new long[] { 1 }, T0);

        var t1 = T0.AddMinutes(5);
        v.OnAttachContainer(Tab, new long[] { 1, 2 }, t1);
        var dto = SmoggFolder.ToDto(v.Vaults)[0].VaultContainer[0];            // mientras tanto se guarda la completa
        Assert.Single(dto.Items);
        Assert.Equal(T0, dto.LastUpdate);

        v.ResolvePending(t1.AddSeconds(31));
        Assert.Equal(1, missing);
        var tab = v.Vaults[0].Tabs[0];
        Assert.Equal(new[] { new SlotItem(5, 7) }, tab.Items);
        Assert.Equal(T0, tab.LastUpdate);
    }

    [Fact]
    public void B5_al_cambiar_de_mapa_no_se_usan_los_ids_del_anterior()
    {
        var r = new Rig();
        r.D.Items.OnNewItem(1, 5, 7, 0, null, T0);
        var join = Map.Operation("Join");
        r.D.OnMessage(new PhotonMessage(PhotonMessageKind.Response, 1, 0, new() { [Map.OperationCodeParam] = join.Code, [join["objectId"]] = 10L, [join["nombre"]] = "W" }));
        OpenGuild(r.D.Vaults);
        r.D.Vaults.OnAttachContainer(Tab, new long[] { 1 }, T0);
        r.D.Items.OnNewItem(1, 9, 99, 0, null, T0);                            // el ítem de verdad llega después
        r.D.Vaults.ResolvePending(T0.AddSeconds(1));
        Assert.Equal(new SlotItem(9, 99), r.D.Vaults.Vaults[0].Tabs[0].Items[0]);
    }

    // ---------- paquetes ----------

    [Fact]
    public void B6_repetidos_y_dos_adaptadores_por_tandas_cuentan_una_vez()
    {
        var r = new Rig();
        var a = r.LootPacket(); var b = r.LootPacket();                        // dos loots iguales de verdad: distinta secuencia
        foreach (var p in new[] { a, b, a, b }) r.Parser.ReceiveUdpPayload(p);
        Assert.Equal(2, r.Loot.Count);
        Assert.Equal(2, r.Parser.Repeated);

        // un mensaje en fragmentos retransmitido entero
        var def = Map.Event("OtherGrabbedLoot");
        var msg = PhotonWriter.Event(1, new() { [def["deQuien"]] = new string('x', 300), [def["quien"]] = "y", [def["esPlata"]] = false, [def["item"]] = 5, [def["cantidad"]] = 1, [Map.EventCodeParam] = def.Code });
        for (int i = 0; i < 2; i++) foreach (var f in PhotonWriter.Fragmented(msg, 100)) r.Parser.ReceiveUdpPayload(f);
        Assert.Equal(3, r.Loot.Count);
    }

    [Fact]
    public void C1_listas_anidadas_y_fragmentos_enormes_no_tiran_el_programa()
    {
        foreach (byte type in new byte[] { 23, 20 })                           // lista de listas y diccionario de diccionarios
        {
            var deep = new List<byte> { 1, 1, 1 };
            for (int i = 0; i < 200_000; i++) deep.AddRange(type == 23 ? new byte[] { 23, 1 } : new byte[] { 20, 9 });
            var bytes = deep.ToArray();
            Assert.Throws<InvalidDataException>(() => { Protocol18Reader.ReadMessage(PhotonMessageKind.Event, bytes); });
        }

        var r = new Rig();
        var frag = PhotonWriter.Fragmented(new byte[40], 20)[0];
        frag[12 + 12 + 12] = 1;                                                // dice que el mensaje entero pesa 16 MB
        r.Parser.ReceiveUdpPayload(frag);
        Assert.Equal(1, r.Parser.Errors);
    }

    // ---------- envíos y archivos ----------

    private sealed class Sink : ICloudSink
    {
        public readonly List<System.Text.Json.Nodes.JsonNode> Payloads = new();
        public bool CanSendVaults => false;
        public string LastError => "";
        public Task<PushResult> PushAsync(string kind, System.Text.Json.Nodes.JsonNode payload, CancellationToken ct)
        {
            Payloads.Add(payload.DeepClone());
            return Task.FromResult(PushResult.Ok);
        }
    }

    [Fact]
    public async Task C2_los_estimados_se_cortan_por_tamano()
    {
        var r = new Rig();
        for (int i = 0; i < 3000; i++) for (int q = 0; q < 5; q++)
            r.D.Items.SetEstimate($"T{4 + i % 5}_ARMOR_LEATHER_ROYAL_SET{i:D4}@{i % 4 + 1}", q, new Estimate(99_999_999_999 + i, T0));
        var sink = new Sink();
        await new CloudExporter(r.D, sink, _ => { }, () => T0, (_, _) => Task.CompletedTask).FlushAsync(default);
        Assert.Equal(3000, sink.Payloads.SelectMany(p => p["items"]!.AsObject().Select(x => x.Key)).Distinct().Count());
        // como lo cuenta la web: jsonb agrega un espacio después de cada ":" y ","
        Assert.All(sink.Payloads, p => { var s = p.ToJsonString(); Assert.True(s.Length + s.Count(c => c is ':' or ',') < 300_000); });
    }

    [Fact]
    public async Task C4_si_no_se_sabe_quien_salio_la_party_no_se_manda()
    {
        var r = new Rig(); var me = Guid.NewGuid();
        r.D.Party.OnPartyJoined(new[] { me, Guid.NewGuid() }, new[] { "Yo", "B" }, T0);
        r.D.Party.OnPlayerLeft(me, T0);                                        // el programa todavía no sabe que "Yo" es uno
        Assert.True(r.D.Party.Uncertain);
        var api = new Api();
        await new CtaSync(r.D, api, _ => { }, () => r.Now).TickAsync(default);
        Assert.Equal(0, api.PartyTries);
        r.D.Party.OnJoin(1, me, "Yo");
        Assert.False(r.D.Party.Uncertain);
        Assert.Empty(r.D.Party.MemberNames);
    }

    [Fact]
    public async Task Si_la_web_no_guarda_la_party_se_avisa_el_motivo_y_se_reintenta()
    {
        var r = new Rig(); var api = new Api { PartyReason = "falta aprobar" }; var logs = new List<string>();
        var s = new CtaSync(r.D, api, logs.Add, () => r.Now);
        r.D.Party.OnPartyJoined(new[] { Guid.NewGuid() }, new[] { "W" }, T0);
        await Run(r, s, TimeSpan.FromMinutes(5));
        Assert.Single(logs, l => l.Contains("falta aprobar"));
        Assert.DoesNotContain(logs, l => l.StartsWith("Party enviada"));
        api.PartyReason = null;
        await Run(r, s, TimeSpan.FromMinutes(10));
        Assert.Single(logs, l => l.StartsWith("Party enviada"));
    }

    [Fact]
    public void D1_si_solo_cambia_la_fecha_del_estimado_se_guarda_cada_un_minuto()
    {
        var dir = TempDir();
        try
        {
            var r = new Rig();
            var ex = new SmoggExporter(r.D, new SmoggFolder(dir), _ => { }, () => r.Now);
            void See(long value) => r.D.Items.SetEstimate("T4_BAG", 1, new Estimate(value, r.Now));
            See(5); Assert.Single(ex.Flush());
            r.Now = T0.AddSeconds(3); See(5); Assert.Empty(ex.Flush());
            Assert.Single(ex.Flush(closing: true));
            r.Now = T0.AddSeconds(6); See(6); Assert.Single(ex.Flush());       // otro valor: enseguida
            r.Now = T0.AddSeconds(9); See(6); Assert.Empty(ex.Flush());
            r.Now = T0.AddSeconds(70); Assert.Single(ex.Flush());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
