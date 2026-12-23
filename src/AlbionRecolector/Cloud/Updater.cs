using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Actualiza el mismo AlbionRecolector.exe con el último Release publicado en GitHub (tecla U o <c>--actualizar</c>).
/// 1) pregunta a la API de GitHub por el último Release y su AlbionRecolector.exe; 2) lo baja al lado como «.nuevo» y
/// comprueba tamaño y SHA-256 (el que informa GitHub); 3) renombra el .exe abierto a «.viejo» (Windows deja renombrar un
/// .exe en uso), pone el nuevo con el mismo nombre y lo abre con las mismas opciones; 4) el «.viejo» se borra al arrancar.
/// No queda ninguna copia aparte. Necesita que el repo sea público: si no, GitHub contesta 404 y no se hace nada.
/// </summary>
public static class Updater
{
    public const string Repo = "raulekisde-commits/AlbionRecolector";
    public const string AssetName = "AlbionRecolector.exe";
    public const string NewSuffix = ".nuevo";
    public const string OldSuffix = ".viejo";

    public sealed record Release(string Tag, Version Version, string Url, long Size, string? Sha256);

    /// <summary>"v0.4.0" → 0.4.0; null si el tag no es una versión.</summary>
    public static Version? ParseTag(string? tag)
    {
        tag = tag?.Trim().TrimStart('v', 'V');
        return Version.TryParse(tag, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    public static Version Current => ParseTag(CloudConfig.Version) ?? new Version(0, 0, 0);

    /// <summary>Lee la respuesta de /releases/latest. null si no trae el .exe o el tag no es una versión.</summary>
    public static Release? ParseLatest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        if (ParseTag(tag) is not { } version || !root.TryGetProperty("assets", out var assets)) return null;
        foreach (var a in assets.EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != AssetName) continue;
            var url = a.GetProperty("browser_download_url").GetString();
            if (url == null || !url.StartsWith("https://github.com/", StringComparison.Ordinal)) return null;
            string? sha = null;
            if (a.TryGetProperty("digest", out var dg) && dg.GetString() is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal))
                sha = digest["sha256:".Length..].ToLowerInvariant();
            return new Release(tag!, version, url, a.GetProperty("size").GetInt64(), sha);
        }
        return null;
    }

    private static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RecolectorSmogg", CloudConfig.Version));
        return http;
    }

    /// <summary>El último Release, o null (sin internet, repo privado, sin .exe). El motivo va a <paramref name="detail"/>.</summary>
    public static async Task<Release?> LatestAsync(Action<string> detail, CancellationToken ct)
    {
        try
        {
            using var http = NewClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                detail(res.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "Buscar actualización: GitHub no muestra los Releases (¿el repo sigue privado?)."
                    : $"Buscar actualización: GitHub respondió {(int)res.StatusCode}.");
                return null;
            }
            return ParseLatest(await res.Content.ReadAsStringAsync(ct));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) detail($"Buscar actualización: {e.Message}");
            return null;
        }
    }

    /// <summary>El .exe que está corriendo (null con <c>dotnet run</c>: ahí no hay nada que reemplazar).</summary>
    public static string? ExePath
    {
        get
        {
            var p = Environment.ProcessPath;
            return p != null && Path.GetFileName(p).Equals(AssetName, StringComparison.OrdinalIgnoreCase) ? p : null;
        }
    }

    /// <summary>Borra el .exe viejo y una descarga a medias que hayan quedado de la última actualización.</summary>
    public static void CleanUp(string exe)
    {
        foreach (var f in new[] { exe + OldSuffix, exe + NewSuffix })
        {
            try { if (File.Exists(f)) File.Delete(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Baja el .exe nuevo al lado del actual y lo comprueba. Devuelve la ruta del «.nuevo», o null y el motivo.</summary>
    public static async Task<string?> DownloadAsync(Release r, string exe, Action<string> log, CancellationToken ct)
    {
        var tmp = exe + NewSuffix;
        try
        {
            using var http = NewClient();
            using var res = await http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();
            await using (var src = await res.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                await src.CopyToAsync(dst, ct);
            if (!Verify(tmp, r, out var why)) { File.Delete(tmp); log("La descarga no llegó bien (" + why + "): no se cambió nada."); return null; }
            return tmp;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            try { File.Delete(tmp); } catch (Exception) { }
            if (!ct.IsCancellationRequested) log($"No se pudo bajar la versión nueva ({e.Message}): no se cambió nada.");
            return null;
        }
    }

    public static bool Verify(string file, Release r, out string why)
    {
        why = string.Empty;
        var len = new FileInfo(file).Length;
        if (len != r.Size) { why = $"pesa {len} bytes y tenía que pesar {r.Size}"; return false; }
        if (r.Sha256 == null) return true;   // Releases viejos de GitHub no informan el SHA-256
        using var fs = File.OpenRead(file);
        var got = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        if (got != r.Sha256) { why = "el SHA-256 no coincide"; return false; }
        return true;
    }

    /// <summary>Pone el .exe nuevo en lugar del actual (mismo nombre y carpeta). Si algo falla, deja el viejo como estaba.</summary>
    public static bool Swap(string exe, string downloaded, out string error)
    {
        error = string.Empty;
        var old = exe + OldSuffix;
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(downloaded, exe); }
            catch (Exception) { File.Move(old, exe); throw; }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = e.Message;
            return false;
        }
    }

    /// <summary>Abre el .exe (ya actualizado) con las mismas opciones, en una ventana nueva.</summary>
    public static void Relaunch(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in args) if (a != "--actualizar") psi.ArgumentList.Add(a);
        Process.Start(psi);
    }
}
