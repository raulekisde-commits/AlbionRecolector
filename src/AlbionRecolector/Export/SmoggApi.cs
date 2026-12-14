using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlbionRecolector.Albion;

namespace AlbionRecolector.Export;

/// <summary>El CTA que está en curso en la web (rpc recolector_pub_cta_active).</summary>
public sealed record ActiveCta(string Phase, string GuildId, long RunId, DateTime? CreatedUtc)
{
    public const string None = "none", Signups = "signups", Running = "running", Ended = "ended";
    public bool IsActive => Phase is Signups or Running or Ended;
}

/// <summary>Lo que el recolector le dice a la web Smogg. Existe como interfaz para poder probarlo sin red.</summary>
public interface ISmoggApi
{
    /// <summary>Da de alta la instalación (la primera llamada pública la registra) mandando la party actual.</summary>
    Task RegisterAsync(SmoggFolder.PartyDto party, CancellationToken ct);
    Task<ActiveCta> ActiveCtaAsync(CancellationToken ct);
    /// <summary>Devuelve cuántas líneas aceptó el servidor y, si no las tomó, por qué (signups / ended).</summary>
    Task<(int Accepted, string? Reason)> PushLootAsync(ActiveCta cta, IReadOnlyList<LootLine> lines, CancellationToken ct);
    Task PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct);
}

/// <summary>Id y secreto de esta instalación; los genera una vez y los guarda. El servidor solo guarda el hash del secreto.</summary>
public sealed class InstallIdentity
{
    public Guid Id { get; init; }
    public string Secret { get; init; } = string.Empty;

    public static InstallIdentity LoadOrCreate(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                var read = JsonSerializer.Deserialize<InstallIdentity>(File.ReadAllText(file));
                if (read is { Id: var id, Secret.Length: >= 32 } && id != Guid.Empty) return read;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }

        var created = new InstallIdentity { Id = Guid.NewGuid(), Secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant() };
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(created));
        return created;
    }
}

/// <summary>Dónde está el Supabase de la web. Se pasa una vez por argumento y queda guardado.</summary>
public sealed class CloudConfig
{
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;

    public bool IsComplete => Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Key.Length > 20;

    public static CloudConfig Load(string file, string? url, string? key)
    {
        CloudConfig cfg = new();
        try { if (File.Exists(file)) cfg = JsonSerializer.Deserialize<CloudConfig>(File.ReadAllText(file)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException) { }

        url ??= Environment.GetEnvironmentVariable("SMOGG_SUPABASE_URL");
        key ??= Environment.GetEnvironmentVariable("SMOGG_SUPABASE_KEY");
        var changed = false;
        if (!string.IsNullOrWhiteSpace(url) && url.Trim().TrimEnd('/') != cfg.Url) { cfg.Url = url.Trim().TrimEnd('/'); changed = true; }
        if (!string.IsNullOrWhiteSpace(key) && key.Trim() != cfg.Key) { cfg.Key = key.Trim(); changed = true; }
        if (changed && cfg.IsComplete)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(cfg));
        }
        return cfg;
    }
}

/// <summary>Llama las funciones públicas de Supabase (v21, v22 y v24) con la clave pública (anon / publishable).</summary>
public sealed class SupabaseSmoggApi : ISmoggApi
{
    private readonly HttpClient _http;
    private readonly InstallIdentity _id;

    public SupabaseSmoggApi(CloudConfig cfg, InstallIdentity id, HttpClient? http = null)
    {
        _id = id;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.BaseAddress = new Uri(cfg.Url + "/rest/v1/rpc/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("apikey", cfg.Key);
        // las claves viejas son JWT y van también como Bearer; las sb_publishable_... solo en apikey
        if (cfg.Key.StartsWith("eyJ", StringComparison.Ordinal)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Key);
    }

    public async Task RegisterAsync(SmoggFolder.PartyDto party, CancellationToken ct)
    {
        await CallAsync("recolector_pub_push", new Dictionary<string, object?>
        {
            ["p_install"] = _id.Id, ["p_secret"] = _id.Secret, ["p_kind"] = "party", ["p_payload"] = party
        }, ct);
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
        var rows = lines.Select(l => new object?[]
        {
            l.N, l.TimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            l.ByAlliance, l.ByGuild, l.ByName, l.ItemId, l.ItemName, l.Quantity,
            l.FromAlliance, l.FromGuild, l.FromName, l.Region
        }).ToList();
        var args = Install();
        args["p_guild"] = cta.GuildId; args["p_run"] = cta.RunId; args["p_lines"] = rows;
        var r = await CallAsync("recolector_pub_cta_loot_push", args, ct);
        return (r.TryGetProperty("accepted", out var a) ? a.GetInt32() : 0, r.TryGetProperty("reason", out var why) ? why.GetString() : null);
    }

    public async Task PushPartyAsync(ActiveCta cta, IReadOnlyList<string> players, DateTime atUtc, CancellationToken ct)
    {
        var args = Install();
        args["p_guild"] = cta.GuildId; args["p_run"] = cta.RunId; args["p_players"] = players; args["p_at"] = atUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        await CallAsync("recolector_pub_cta_party", args, ct);
    }

    private Dictionary<string, object?> Install() => new() { ["p_install"] = _id.Id, ["p_secret"] = _id.Secret };

    private async Task<JsonElement> CallAsync(string fn, Dictionary<string, object?> args, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(args), Encoding.UTF8, "application/json");
        using var res = await _http.PostAsync(fn, content, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var msg = body;
            try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("message", out var m)) msg = m.GetString() ?? body; } catch (JsonException) { }
            throw new HttpRequestException($"{fn}: {msg} (HTTP {(int)res.StatusCode})");
        }
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        return doc.RootElement.Clone();
    }
}
