using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace AlbionRecolector.Cloud;

/// <summary>
/// <c>AlbionRecolector.exe --login</c>: vincula este programa con la cuenta de Discord de la web Smogg sin copiar claves a mano.
/// 1) escucha SOLO en 127.0.0.1 (esta PC) en un puerto libre; 2) abre la web con ?vincular=PUERTO&amp;state=CÓDIGO; 3) la persona entra con Discord
/// y toca "Vincular recolector"; 4) la web le manda al programa (POST a 127.0.0.1) el enlace SMGR1.… con la clave personal si la cuenta está
/// autorizada (staff) o el enlace público si no. El código "state" es de un solo uso y evita que otra página le entregue un enlace ajeno.
/// </summary>
public static class LoginFlow
{
    /// <summary>Dirección pública de la web Smogg (la de DESPLIEGUE.md). <c>--web URL</c> la reemplaza.</summary>
    public const string DefaultWebUrl = "https://smogg-web-stock.raulekisde.workers.dev";

    private const int MaxBody = 8192;

    public static string NewState() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>La web tiene que ser https (o localhost para probar).</summary>
    public static bool IsValidWebUrl(string? web, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(web, UriKind.Absolute, out var u)) return false;
        bool local = u.Host is "localhost" or "127.0.0.1";
        if (u.Scheme != Uri.UriSchemeHttps && !(local && u.Scheme == Uri.UriSchemeHttp)) return false;
        uri = u;
        return true;
    }

    public static string BuildUrl(Uri web, int port, string state) =>
        web.GetLeftPart(UriPartial.Authority) + "/?vincular=" + port + "&state=" + Uri.EscapeDataString(state);

    /// <summary>Lee el POST de la web. Devuelve el enlace si el código coincide; si no, null y el motivo.</summary>
    public static CloudConfig? Accept(string body, string? origin, Uri web, string state, out string error)
    {
        error = string.Empty;
        if (!string.IsNullOrEmpty(origin) && origin != "null"
            && !string.Equals(origin.TrimEnd('/'), web.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        { error = "El pedido no vino de la web de Smogg."; return null; }
        var form = HttpUtility.ParseQueryString(body);
        var got = Encoding.UTF8.GetBytes(form["state"] ?? "");
        var want = Encoding.UTF8.GetBytes(state);
        if (got.Length != want.Length || !CryptographicOperations.FixedTimeEquals(got, want))
        { error = "Código de vinculación incorrecto o vencido."; return null; }
        var cfg = CloudConfig.FromLink(form["link"], out error);
        return cfg;
    }

    public static async Task<CloudConfig?> RunAsync(Uri web, Action<string> log, Action<string> openBrowser, TimeSpan timeout, CancellationToken ct = default)
    {
        var state = NewState();
        HttpListener? listener = null;
        int port = 0;
        for (int tries = 0; tries < 30 && listener == null; tries++)
        {
            port = Random.Shared.Next(49152, 65000);
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { l.Start(); listener = l; }
            catch (HttpListenerException) { l.Close(); }
        }
        if (listener == null) { log("No se pudo abrir un puerto local para recibir la vinculación."); return null; }

        using (listener)
        {
            var url = BuildUrl(web, port, state);
            log("Abriendo la web para vincular. Si no se abre sola, copiá esta dirección en el navegador:");
            log("  " + url);
            try { openBrowser(url); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            log("Entrá con Discord y tocá «Vincular recolector». Esperando… (5 minutos como máximo)");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var reg = cts.Token.Register(() => { try { listener.Stop(); } catch (ObjectDisposedException) { } });
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { break; }

                var req = ctx.Request;
                if (req.HttpMethod != "POST" || req.Url?.AbsolutePath != "/cb") { await Reply(ctx, 404, "No es acá."); continue; }
                if (req.ContentLength64 > MaxBody) { await Reply(ctx, 413, "Demasiado grande."); continue; }
                string body;
                using (var rd = new StreamReader(req.InputStream, Encoding.UTF8, false, 1024, true))
                {
                    var buf = new char[MaxBody + 1];
                    int n = await rd.ReadBlockAsync(buf, 0, buf.Length);
                    if (n > MaxBody) { await Reply(ctx, 413, "Demasiado grande."); continue; }
                    body = new string(buf, 0, n);
                }
                var cfg = Accept(body, req.Headers["Origin"], web, state, out var err);
                if (cfg == null) { log("Se rechazó un pedido: " + err); await Reply(ctx, 400, err); continue; }
                await Reply(ctx, 200, cfg.HasKey
                    ? "Listo: recolector vinculado con tu cuenta. Ya podés cerrar esta pestaña."
                    : "Listo: recolector vinculado (tu cuenta manda party y estimados). Ya podés cerrar esta pestaña.");
                return cfg;
            }
        }
        log("Se acabó el tiempo sin recibir la vinculación.");
        return null;
    }

    private static async Task Reply(HttpListenerContext ctx, int status, string text)
    {
        try
        {
            var html = "<!doctype html><meta charset=utf-8><title>AlbionRecolector</title><body style=\"font-family:sans-serif;padding:2em\"><p>"
                       + WebUtility.HtmlEncode(text) + "</p>";
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
        finally { try { ctx.Response.Close(); } catch (Exception) { } }
    }

    public static void OpenBrowser(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}
