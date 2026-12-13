using AlbionRecolector.Cloud;

namespace VincularRecolector;

// Doble clic: abre la web, entrás con Discord, tocás «Vincular recolector» y la clave queda guardada.
// Es lo mismo que `AlbionRecolector.exe --login`, para quien no quiere abrir el cmd.
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        void Log(string m) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
        var code = await RunAsync(args, Log);
        Console.WriteLine();
        Console.Write("Presioná una tecla para cerrar…");
        if (!Console.IsInputRedirected) Console.ReadKey(true);
        return code;
    }

    private static async Task<int> RunAsync(string[] args, Action<string> log)
    {
        // opcional: VincularRecolector.exe --web https://otra-direccion
        string? webArg = null;
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--web" && i + 1 < args.Length) webArg = args[++i];

        if (!LoginFlow.IsValidWebUrl(webArg ?? LoginFlow.DefaultWebUrl, out var web))
        {
            log("La dirección de la web tiene que ser https://…");
            return 1;
        }

        log("Se abre la web en tu navegador: entrá con Discord y tocá «Vincular recolector».");
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        var linked = await LoginFlow.RunAsync(web, log, LoginFlow.OpenBrowser, TimeSpan.FromMinutes(5), cancel.Token);
        if (linked == null) return 1;

        linked.Save(CloudConfig.DefaultPath);
        log(linked.HasKey
            ? "Vinculado con tu cuenta: además de party y estimados, se mandan las pestañas del banco. Guardado en " + CloudConfig.DefaultPath
            : "Vinculado: tu cuenta no está autorizada para las pestañas, así que se manda party y estimados. Guardado en " + CloudConfig.DefaultPath);
        log("Ya podés abrir AlbionRecolector.exe normalmente.");
        return 0;
    }
}
