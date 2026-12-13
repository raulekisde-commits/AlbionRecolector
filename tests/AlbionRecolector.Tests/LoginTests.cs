using System.Net.Http;
using AlbionRecolector.Cloud;
using Xunit;

namespace AlbionRecolector.Tests;

public class LoginTests
{
    private static readonly Uri Web = new("https://smogg.example");

    [Fact]
    public void UrlDeLaWeb_solo_https_o_localhost()
    {
        Assert.True(LoginFlow.IsValidWebUrl("https://smogg.example", out _));
        Assert.True(LoginFlow.IsValidWebUrl("http://localhost:8080", out _));
        Assert.False(LoginFlow.IsValidWebUrl("http://smogg.example", out _));
        Assert.False(LoginFlow.IsValidWebUrl("hola", out _));
    }

    [Fact]
    public void Accept_con_codigo_correcto_devuelve_la_clave()
    {
        var link = CloudConfig.ToLink(new CloudConfig("https://x.supabase.co", new string('a', 20), "smgr_" + new string('b', 20)));
        var body = "state=ABC&link=" + Uri.EscapeDataString(link);
        var cfg = LoginFlow.Accept(body, "https://smogg.example", Web, "ABC", out var err);
        Assert.NotNull(cfg); Assert.True(cfg!.HasKey); Assert.Empty(err);
    }

    [Fact]
    public void Accept_rechaza_codigo_u_origen_ajeno()
    {
        var link = CloudConfig.ToLink(new CloudConfig("https://x.supabase.co", new string('a', 20), ""));
        var body = "state=XXX&link=" + Uri.EscapeDataString(link);
        Assert.Null(LoginFlow.Accept(body, null, Web, "ABC", out var e1)); Assert.NotEmpty(e1);
        Assert.Null(LoginFlow.Accept("state=ABC&link=" + Uri.EscapeDataString(link), "https://malo.example", Web, "ABC", out var e2)); Assert.NotEmpty(e2);
        Assert.Null(LoginFlow.Accept("state=ABC&link=basura", null, Web, "ABC", out _));
    }

    [Fact]
    public async Task RunAsync_recibe_el_POST_de_la_web_en_127_0_0_1()
    {
        var link = CloudConfig.ToLink(new CloudConfig("https://x.supabase.co", new string('a', 20), "smgr_" + new string('b', 20)));
        var opened = new TaskCompletionSource<string>();
        var run = LoginFlow.RunAsync(Web, _ => { }, u => opened.SetResult(u), TimeSpan.FromSeconds(20));
        var url = new Uri(await opened.Task);
        var q = System.Web.HttpUtility.ParseQueryString(url.Query);
        using var http = new HttpClient();
        var bad = await http.PostAsync($"http://127.0.0.1:{q["vincular"]}/cb", new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = "mal", ["link"] = link }));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        var ok = await http.PostAsync($"http://127.0.0.1:{q["vincular"]}/cb", new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = q["state"]!, ["link"] = link }));
        Assert.True(ok.IsSuccessStatusCode);
        var cfg = await run;
        Assert.NotNull(cfg); Assert.True(cfg!.HasKey);
    }
}
