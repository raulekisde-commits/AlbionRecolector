using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlbionRecolector.Cloud;

public enum PushResult
{
    /// <summary>Lo guardó la web.</summary>
    Ok,
    /// <summary>Sin conexión, la web ocupada o límite de envíos: se reintenta más tarde con el mismo dato.</summary>
    Retry,
    /// <summary>La web rechazó este envío (formato o tamaño): se reintenta más tarde, pero no a cada rato.</summary>
    Rejected,
    /// <summary>La clave no sirve (inválida o revocada): no tiene sentido seguir mandando.</summary>
    Fatal
}

/// <summary>Lo que necesita CloudExporter para mandar un lote (así se prueba sin internet).</summary>
public interface ICloudSink
{
    /// <summary>Hay clave personal: se pueden mandar las pestañas del banco (datos restringidos).</summary>
    bool CanSendVaults { get; }
    Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct);
    /// <summary>Pestañas que se siguen en la web ("lugar|guid", en minúsculas el guid); null = no se pudo saber.</summary>
    Task<IReadOnlySet<string>?> TrackedAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(null);
    string LastError { get; }
}

/// <summary>Manda un lote a la función recolector_push de Supabase (POST de JSON). Solo escribe en la web; no toca el juego.</summary>
public sealed class CloudSender : ICloudSink
{
    private readonly HttpClient _http;
    private readonly CloudConfig _cfg;

    private readonly InstallId _install;

    public CloudSender(CloudConfig cfg, InstallId install, HttpMessageHandler? handler = null)
    {
        _cfg = cfg;
        _install = install;
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public bool CanSendVaults => _cfg.HasKey;

    public string LastError { get; private set; } = string.Empty;

    public async Task<IReadOnlySet<string>?> TrackedAsync(CancellationToken ct)
    {
        if (!_cfg.HasKey) return null;
        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.TrackUrl)
        {
            Content = new StringContent(new JsonObject { ["p_key"] = _cfg.Key }.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("apikey", _cfg.AnonKey);
        req.Headers.Add(CloudConfig.VersionHeader, CloudConfig.Version);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;   // web sin la migración v44, clave revocada… lo resuelve el envío
            var tabs = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["tabs"] as JsonArray;
            return tabs?.Select(t => t!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    public async Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct)
    {
        // pestañas y energía sifonada: con la clave personal; party y estimados: con la identidad anónima de esta instalación
        var restricted = kind is "vaults" or "embo";
        if (restricted && !_cfg.HasKey) { LastError = "no hay clave personal"; return PushResult.Rejected; }
        var body = (restricted
            ? new JsonObject { ["p_key"] = _cfg.Key, ["p_kind"] = kind, ["p_payload"] = payload.DeepClone() }
            : new JsonObject { ["p_install"] = _install.Id.ToString(), ["p_secret"] = _install.Secret, ["p_kind"] = kind, ["p_payload"] = payload.DeepClone() }
        ).ToJsonString();
        using var req = new HttpRequestMessage(HttpMethod.Post, kind == "embo" ? _cfg.EmboPushUrl : restricted ? _cfg.PushUrl : _cfg.PublicPushUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("apikey", _cfg.AnonKey);
        req.Headers.Add(CloudConfig.VersionHeader, CloudConfig.Version);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode) { LastError = string.Empty; return PushResult.Ok; }

            var text = await res.Content.ReadAsStringAsync(ct);
            string? code = null, message = null;
            try
            {
                var j = JsonNode.Parse(text);
                code = j?["code"]?.ToString();
                message = j?["message"]?.ToString();
            }
            catch (JsonException) { }
            LastError = $"HTTP {(int)res.StatusCode}{(message != null ? ": " + message : string.Empty)}";

            if (code == "42501" || res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return PushResult.Fatal;
            if (code == "PGRST202" || res.StatusCode == HttpStatusCode.NotFound)
            {
                LastError = kind == "embo"
                    ? "La web todavía no recibe la energía sifonada: falta correr migracion_embo_v42.sql en Supabase."
                    : "La web todavía no tiene la función del recolector: falta correr migracion_recolector_v20.sql y migracion_recolector_v21.sql en Supabase.";
                return PushResult.Rejected;
            }
            if (message == "rate_limit" || res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                || (int)res.StatusCode >= 500) return PushResult.Retry;
            return PushResult.Rejected;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            LastError = "sin conexión (" + e.Message + ")";
            return PushResult.Retry;
        }
    }
}
