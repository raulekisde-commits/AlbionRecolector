using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace AlbionRecolector.Cloud;

/// <summary>
/// Identidad anónima de esta instalación para los datos públicos: un id y un secreto al azar que se generan la primera vez y quedan en
/// %APPDATA%\AlbionRecolector\instalacion.json. La web guarda solo el hash del secreto: así nadie puede escribir bajo el id de otra
/// instalación (ni pisar su party ni sus reportes). No lleva nombre, cuenta ni nada del jugador.
/// </summary>
public sealed record InstallId(Guid Id, string Secret)
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AlbionRecolector", "instalacion.json");

    public static InstallId Generate() => new(Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());

    public static InstallId LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var o = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
                if (Guid.TryParse(o?["id"]?.GetValue<string>(), out var id) && o?["secret"]?.GetValue<string>() is { Length: >= 32 } secret)
                {
                    return new InstallId(id, secret);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }

        var created = Generate();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new JsonObject { ["id"] = created.Id.ToString(), ["secret"] = created.Secret }.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return created;
    }
}
