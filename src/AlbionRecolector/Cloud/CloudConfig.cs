using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlbionRecolector.Cloud;

/// <summary>
/// A dónde y con qué clave se mandan los datos a la web Smogg. Todo viaja en un solo "enlace" que genera la web
/// (Pestañas y recolector → Recolector en la nube → Crear clave): <c>SMGR1.</c> + base64url({"u": url de Supabase, "a": clave pública, "k": clave de este usuario}).
/// La clave pública (anon / publishable) es la misma que ya baja cualquiera que abre la web.
/// "k" es la clave personal que crea staff: se puede revocar desde la web y solo sirve para mandar las pestañas del banco / cofre
/// (datos restringidos). Si "k" viene vacía es el enlace público: con él cualquiera manda estimados y party (datos públicos).
/// Hay dos tipos de datos:
///  - públicos (estimados de ítems y party): los manda toda instalación, con o sin clave personal;
///  - restringidos (pestañas del banco / cofre): solo con clave personal.
/// </summary>
public sealed record CloudConfig(string Url, string AnonKey, string Key)
{
    /// <summary>Tiene clave personal (puede mandar pestañas del banco).</summary>
    public bool HasKey => Key.Length > 0;

    public const string Prefix = "SMGR1.";

    /// <summary>Versión del programa en cada envío: la web puede saber (o frenar) qué versión quedó vieja después de un parche.</summary>
    public const string VersionHeader = "x-recolector-version";

    public static string Version => typeof(CloudConfig).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";

    /// <summary>
    /// Enlace público de la web Smogg (sin clave personal: solo party y estimados). Viene de fábrica para no tener que pasarlo a mano;
    /// no tiene nada secreto (es la dirección de la web y su clave publishable, la misma que baja cualquiera que abre la página).
    /// <c>--nube ENLACE</c> lo reemplaza (por ejemplo con el enlace con clave personal para mandar también las pestañas del banco).
    /// </summary>
    public const string DefaultPublicLink = "SMGR1.eyJ1IjoiaHR0cHM6Ly96cnVxZnNrbnByaWh1Y3B3dXVzYS5zdXBhYmFzZS5jbyIsImEiOiJzYl9wdWJsaXNoYWJsZV82a0RPdlRMYjBCVkMwT1RkYjVZWU1nX3FXNkdjWThJIiwiayI6IiJ9";

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AlbionRecolector", "nube.json");

    /// <summary>Endpoint de la función que recibe los datos.</summary>
    public string TrackUrl => Url.TrimEnd('/') + "/rest/v1/rpc/recolector_track";
    public string PushUrl => Url.TrimEnd('/') + "/rest/v1/rpc/recolector_push";

    /// <summary>Endpoint de los datos públicos (estimados y party): se identifica con el id y secreto de esta instalación.</summary>
    /// <summary>Filas y tramos del log de energía sifonada (clave personal, migración v42 de la web).</summary>
    public string EmboPushUrl => Url.TrimEnd('/') + "/rest/v1/rpc/recolector_embo_push";

    public string PublicPushUrl => Url.TrimEnd('/') + "/rest/v1/rpc/recolector_pub_push";

    public static CloudConfig? FromLink(string? link, out string error)
    {
        error = string.Empty;
        link = link?.Trim();
        if (string.IsNullOrEmpty(link) || !link.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "El enlace tiene que empezar con " + Prefix + " (copialo de la web Smogg: Pestañas y recolector → Recolector en la nube).";
            return null;
        }
        try
        {
            var b64 = link[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var o = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)))?.AsObject();
            var cfg = new CloudConfig(o?["u"]?.GetValue<string>() ?? "", o?["a"]?.GetValue<string>() ?? "", o?["k"]?.GetValue<string>() ?? "");
            if (!Uri.TryCreate(cfg.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "El enlace no trae una dirección https válida.";
                return null;
            }
            if (cfg.AnonKey.Length < 16 || (cfg.Key.Length is > 0 and < 16))
            {
                error = "Al enlace le faltan claves.";
                return null;
            }
            return cfg;
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or NullReferenceException)
        {
            error = "No se pudo leer el enlace (¿se cortó al copiarlo?).";
            return null;
        }
    }

    public static string ToLink(CloudConfig c)
    {
        var json = new JsonObject { ["u"] = c.Url, ["a"] = c.AnonKey, ["k"] = c.Key }.ToJsonString();
        return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static CloudConfig? Load(string path)
    {
        try
        {
            return File.Exists(path) ? FromLink(File.ReadAllText(path), out _) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToLink(this));
    }
}
