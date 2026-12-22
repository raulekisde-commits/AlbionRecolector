using System.Runtime.InteropServices;

namespace AlbionRecolector;

/// <summary>
/// La consola del Recolector de Smogg: título de la ventana, encabezado y cada mensaje con hora, etiqueta y color
/// (verde lo que salió bien, amarillo los avisos, rojo los errores, violeta el CTA). Varios hilos escriben a la vez,
/// así que cada línea se escribe entera bajo un candado.
/// </summary>
public static class ConsoleUi
{
    public const string AppName = "Recolector de Smogg";

    private static readonly object Gate = new();

    public enum Kind { Info, Ok, Warn, Error, Cta, Key }

    public static void Setup()
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.Title = AppName;
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException or InvalidOperationException) { }
        DisableQuickEdit();
    }

    /// <summary>
    /// En la consola clásica de Windows un clic empieza a seleccionar texto y congela el programa hasta apretar una tecla.
    /// Se apaga; para copiar queda clic derecho en el título → Editar → Marcar.
    /// </summary>
    private static void DisableQuickEdit()
    {
        const int stdInput = -10;
        const uint quickEdit = 0x0040, extendedFlags = 0x0080;
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected) return;
        try
        {
            var handle = GetStdHandle(stdInput);
            if (GetConsoleMode(handle, out var mode)) SetConsoleMode(handle, (mode & ~quickEdit) | extendedFlags);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static void Banner(string version)
    {
        lock (Gate)
        {
            const int width = 44;
            var title = $"{AppName}  v{version}";
            var pad = Math.Max(0, width - title.Length);
            Write(ConsoleColor.Cyan, "  ╔" + new string('═', width) + "╗\n");
            Write(ConsoleColor.Cyan, "  ║" + new string(' ', pad / 2) + title + new string(' ', pad - pad / 2) + "║\n");
            Write(ConsoleColor.Cyan, "  ╚" + new string('═', width) + "╝\n");
            Console.WriteLine();
        }
    }

    /// <summary>Un mensaje con hora y etiqueta: <c>21:04:13  CTA   Log de CTA activado…</c>.</summary>
    public static void Log(string tag, string message, Kind kind = Kind.Info)
    {
        lock (Gate)
        {
            Write(ConsoleColor.DarkGray, $"{DateTime.Now:HH:mm:ss}  ");
            Write(TagColor(kind), tag.PadRight(7));
            Write(TextColor(kind), message + "\n");
        }
    }

    /// <summary>Elige el color por el texto, para los mensajes que llegan de las otras clases como Action&lt;string&gt;.</summary>
    public static Kind Guess(string message)
    {
        if (message.StartsWith("No se pudo abrir ningún", StringComparison.Ordinal) || message.Contains("rechazó", StringComparison.Ordinal)
            || message.StartsWith("SIN ", StringComparison.Ordinal))
            return Kind.Error;
        if (message.StartsWith("No se pudo", StringComparison.Ordinal) || message.StartsWith("Ojo", StringComparison.Ordinal)
            || message.StartsWith("Aún no", StringComparison.Ordinal) || message.StartsWith("Se acabó", StringComparison.Ordinal)
            || message.StartsWith("La web no tomó", StringComparison.Ordinal) || message.Contains("tardó demasiado", StringComparison.Ordinal))
            return Kind.Warn;
        if (message.StartsWith("Web ✓", StringComparison.Ordinal) || message.StartsWith("Vinculado", StringComparison.Ordinal)
            || message.StartsWith("Se recuperó", StringComparison.Ordinal) || message.StartsWith("Llegó tráfico", StringComparison.Ordinal))
            return Kind.Ok;
        return Kind.Info;
    }

    /// <summary>Un recuadro para lo importante (CTA activado / terminado).</summary>
    public static void Highlight(string tag, string message, Kind kind)
    {
        lock (Gate)
        {
            var line = new string('─', Math.Min(70, message.Length + 4));
            Write(TagColor(kind), "          " + line + "\n");
            Log(tag, message, kind);
            Write(TagColor(kind), "          " + line + "\n");
        }
    }

    /// <summary>
    /// true si el programa se abrió con doble clic (la ventana es solo suya): al terminar con un error hay que esperar
    /// una tecla, si no la ventana se cierra antes de que se pueda leer el mensaje.
    /// </summary>
    public static bool OwnWindow
    {
        get
        {
            if (!OperatingSystem.IsWindows() || Console.IsInputRedirected) return false;
            try { return GetConsoleProcessList(new uint[4], 4) <= 1; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
    }

    public static void PauseIfOwnWindow()
    {
        if (!OwnWindow) return;
        Console.WriteLine();
        Write(ConsoleColor.Gray, "Presioná una tecla para cerrar…");
        try { Console.ReadKey(true); } catch (InvalidOperationException) { }
    }

    private static ConsoleColor TagColor(Kind kind) => kind switch
    {
        Kind.Ok => ConsoleColor.Green,
        Kind.Warn => ConsoleColor.Yellow,
        Kind.Error => ConsoleColor.Red,
        Kind.Cta => ConsoleColor.Magenta,
        Kind.Key => ConsoleColor.Cyan,
        _ => ConsoleColor.DarkCyan
    };

    private static ConsoleColor TextColor(Kind kind) => kind switch
    {
        Kind.Ok => ConsoleColor.Green,
        Kind.Warn => ConsoleColor.Yellow,
        Kind.Error => ConsoleColor.Red,
        Kind.Cta => ConsoleColor.Magenta,
        Kind.Key => ConsoleColor.White,
        _ => ConsoleColor.Gray
    };

    private static void Write(ConsoleColor color, string text)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write(text);
        Console.ForegroundColor = old;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
}
