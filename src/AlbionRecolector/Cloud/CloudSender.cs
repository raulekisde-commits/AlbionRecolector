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
    Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct);
    string LastError { get; }
}

/// <summary>Manda un lote a la función recolector_push de Supabase (POST de JSON). Solo escribe en la web; no toca el juego.</summary>
public sealed class CloudSender : ICloudSink
{
    private readonly HttpClient _http;
    private readonly CloudConfig _cfg;

    public CloudSender(CloudConfig cfg, HttpMessageHandler? handler = null)
    {
        _cfg = cfg;
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public string LastError { get; private set; } = string.Empty;

    public async Task<PushResult> PushAsync(string kind, JsonNode payload, CancellationToken ct)
    {
        var body = new JsonObject { ["p_key"] = _cfg.Key, ["p_kind"] = kind, ["p_payload"] = payload.DeepClone() }.ToJsonString();
        using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.PushUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("apikey", _cfg.AnonKey);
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
                LastError = "La web todavía no tiene la función del recolector: falta correr migracion_recolector_v20.sql en Supabase.";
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
