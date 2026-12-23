using System.Security.Cryptography;
using AlbionRecolector.Cloud;
using Xunit;

namespace AlbionRecolector.Tests;

public class UpdaterTests
{
    private static string ReleaseJson(string tag, string asset = "AlbionRecolector.exe", long size = 3, string? digest = null, bool draft = false) => $$"""
        {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"assets":[
          {"name":"otra-cosa.zip","browser_download_url":"https://github.com/x/y/releases/download/{{tag}}/otra-cosa.zip","size":1},
          {"name":"{{asset}}","browser_download_url":"https://github.com/raulekisde-commits/AlbionRecolector/releases/download/{{tag}}/{{asset}}",
           "size":{{size}}{{(digest == null ? "" : $",\"digest\":\"{digest}\"")}}}]}
        """;

    [Theory]
    [InlineData("v0.4.0", "0.4.0")]
    [InlineData("0.10.2", "0.10.2")]
    [InlineData("v1.2", "1.2.0")]
    public void Lee_la_version_del_tag(string tag, string want) => Assert.Equal(Version.Parse(want), Updater.ParseTag(tag));

    [Fact]
    public void Tag_que_no_es_version_no_cuenta() => Assert.Null(Updater.ParseTag("loot-wb"));

    [Fact]
    public void Lee_el_ultimo_release_con_su_exe_y_sha()
    {
        var r = Updater.ParseLatest(ReleaseJson("v0.4.0", size: 35_000_000, digest: "sha256:ABCDEF"))!;
        Assert.Equal(new Version(0, 4, 0), r.Version);
        Assert.Equal(35_000_000, r.Size);
        Assert.Equal("abcdef", r.Sha256);
        Assert.EndsWith("/v0.4.0/AlbionRecolector.exe", r.Url);
        Assert.True(r.Version > new Version(0, 3, 0));
    }

    [Fact]
    public void Sin_exe_o_en_borrador_no_hay_actualizacion()
    {
        Assert.Null(Updater.ParseLatest(ReleaseJson("v0.4.0", asset: "AlbionRecolector-v0.4.0-win-x64.zip")));
        Assert.Null(Updater.ParseLatest(ReleaseJson("v0.4.0", draft: true)));
    }

    [Fact]
    public void Comprueba_tamano_y_sha_y_reemplaza_el_mismo_exe()
    {
        var dir = Directory.CreateTempSubdirectory("upd").FullName;
        try
        {
            var exe = Path.Combine(dir, "AlbionRecolector.exe");
            File.WriteAllText(exe, "viejo");
            var nuevo = exe + Updater.NewSuffix;
            File.WriteAllText(nuevo, "nuevo");
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(nuevo))).ToLowerInvariant();

            Assert.False(Updater.Verify(nuevo, new Updater.Release("v9.0.0", new Version(9, 0, 0), "u", 4, sha), out _));        // tamaño
            Assert.False(Updater.Verify(nuevo, new Updater.Release("v9.0.0", new Version(9, 0, 0), "u", 5, new string('0', 64)), out _)); // sha
            Assert.True(Updater.Verify(nuevo, new Updater.Release("v9.0.0", new Version(9, 0, 0), "u", 5, sha), out _));

            Assert.True(Updater.Swap(exe, nuevo, out _));
            Assert.Equal("nuevo", File.ReadAllText(exe));
            Assert.False(File.Exists(nuevo));
            Assert.True(File.Exists(exe + Updater.OldSuffix));

            Updater.CleanUp(exe);   // al volver a abrir: no queda ninguna copia
            Assert.Equal(new[] { "AlbionRecolector.exe" }, Directory.GetFiles(dir).Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, true); }
    }
}
