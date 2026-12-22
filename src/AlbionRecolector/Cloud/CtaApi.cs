using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlbionRecolector.Albion;

namespace AlbionRecolector.Cloud;

/// <summary>El CTA que está en curso en la web (rpc recolector_pub_cta_active).</summary>
public sealed record ActiveCta(string Phase, string GuildId, long RunId, DateTime? CreatedUtc)
{
    public const string None = "none", Signups = "signups", Running = "running", Ended = "ended";
    public bool IsActive => Phase is Signups or Running or Ended;
}

/// <summary>Lo que el recolector le dice a la web sobre el CTA. Es una interfaz para poder probarlo sin red.</summary>
public interface ISmoggApi
{
    /// <summary>Da de alta la instalación en la web (la primera llamada pública la registra).</summary>
    Task RegisterAsync(CancellationToken ct);
    Task<ActiveCta> ActiveCtaAsync(CancellationToken ct);
    /// <summary>Devuelve cuántas líneas aceptó el servidor y, si no las tomó, por qué (signups / ended).</summary>
    Task<(int Accepted, string? Reason)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct);
    /// <summary>Devuelve null si la tomó (o ya la tenía); si no, por qué no.</summary>
    Task<string?> PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct);
    /// <summary>Conexiones de la guild (migración v34). full = estado de todos (al empezar o con una lista nueva).
    /// Devuelve cuántas filas tomó el servidor y, si no las tomó, por qué.</summary>
    Task<(int Accepted, string? Reason)> PushPresenceAsync(ActiveCta cta, string guild, bool full, IReadOnlyList<PresenceChange> rows, CancellationToken ct);
}

/// <summary>
/// Llama las funciones públicas de la web (migraciones v22 y v24) con la misma identidad de instalación y la misma clave
/// pública que el resto de la nube. Solo escribe en la web; no toca el juego.
/// </summary>
public sealed class CtaApi : ISmoggApi
{
    private readonly HttpClient _http;
    private readonly CloudConfig _cfg;
    private readonly InstallId _id;
    private readonly ICloudSink _sink;

    public CtaApi(CloudConfig cfg, InstallId id, ICloudSink sink, HttpMessageHandler? handler = null)
    {
        _cfg = cfg;
        _id = id;
        _sink = sink;
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task RegisterAsync(CancellationToken ct)
    {
        // el alta se hace con el mismo envío público de la party (party vacía: no pisa nada útil)
        var payload = new JsonObject
        {
            ["at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), ["members"] = new JsonArray(), ["players"] = new JsonArray()
        };
        var r = await _sink.PushAsync("party", payload, ct);
        if (r != PushResult.Ok) throw new HttpRequestException(_sink.LastError);
    }

    public async Task<ActiveCta> ActiveCtaAsync(CancellationToken ct)
    {
        var r = await CallAsync("recolector_pub_cta_active", Install(), ct);
        var phase = r.TryGetProperty("phase", out var ph) ? ph.GetString() ?? ActiveCta.None : ActiveCta.None;
        if (phase is not (ActiveCta.Signups or ActiveCta.Running or ActiveCta.Ended)) return new ActiveCta(ActiveCta.None, string.Empty, 0, null);
        DateTime? created = r.TryGetProperty("created_at", out var c) && c.ValueKind == JsonValueKind.String && c.TryGetDateTime(out var dt) ? dt.ToUniversalTime() : null;
        return new ActiveCta(phase, r.GetProperty("guild_id").GetString() ?? string.Empty, r.GetProperty("run_id").GetInt64(), created);
    }

    public async Task<(int Accepted, string? Reason)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct)
    {
        var rows = new JsonArray();
        foreach (var l in lines)
        {
            rows.Add(new JsonArray(
                l.N, l.TimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                l.ByAlliance, l.ByGuild, l.ByName, l.ItemId, l.ItemName, l.Quantity,
                l.FromAlliance, l.FromGuild, l.FromName, l.Region));
        }
        var args = Install();
        args["p_guild"] = cta.GuildId; args["p_run"] = cta.RunId; args["p_lines"] = rows;
        var r = await CallAsync("recolector_pub_cta_loot_push", args, ct);
        return (r.TryGetProperty("accepted", out var a) ? a.GetInt32() : 0, Reason(r));
    }

    public async Task<string?> PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct)
    {
        var args = Install();
        args["p_guild"] = cta.GuildId; args["p_run"] = cta.RunId;
        args["p_players"] = new JsonArray(players.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        args["p_at"] = atUtc.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var r = await CallAsync("recolector_pub_cta_party", args, ct);
        return Reason(r);
    }

    public async Task<(int Accepted, string? Reason)> PushPresenceAsync(ActiveCta cta, string guild, bool full, IReadOnlyList<PresenceChange> rows, CancellationToken ct)
    {
        var arr = new JsonArray();
        foreach (var r in rows) arr.Add(new JsonArray(r.Name, r.Online, r.AtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")));
        var args = Install();
        args["p_guild"] = cta.GuildId; args["p_run"] = cta.RunId; args["p_albion_guild"] = guild; args["p_full"] = full; args["p_rows"] = arr;
        var r2 = await CallAsync("recolector_pub_cta_presence_push", args, ct);
        return (r2.TryGetProperty("accepted", out var a) ? a.GetInt32() : 0, Reason(r2));
    }

    private static string? Reason(JsonElement r) =>
        r.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;

    private JsonObject Install() => new() { ["p_install"] = _id.Id.ToString(), ["p_secret"] = _id.Secret };

    private async Task<JsonElement> CallAsync(string fn, JsonObject args, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.Url.TrimEnd('/') + "/rest/v1/rpc/" + fn)
        {
            Content = new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("apikey", _cfg.AnonKey);
        req.Headers.Add(CloudConfig.VersionHeader, CloudConfig.Version);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var msg = body;
            try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? body; } catch (JsonException) { }
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                msg = "La web todavía no tiene las funciones del CTA: falta correr migracion_cta_loot_v22.sql, migracion_recolector_v24.sql y migracion_cta_conectados_v34.sql en Supabase.";
            }
            throw new HttpRequestException($"{fn}: {msg} (HTTP {(int)res.StatusCode})");
        }
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        return doc.RootElement.Clone();
    }
}
