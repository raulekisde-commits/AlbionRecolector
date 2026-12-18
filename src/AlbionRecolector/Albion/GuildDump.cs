using System.Collections;
using System.Globalization;
using System.Text;
using AlbionRecolector.Photon;
using AlbionRecolector.Protocol;

namespace AlbionRecolector.Albion;

/// <summary>
/// Modo de volcado (--volcar-guild): guarda en un .txt, tal cual llegan, los mensajes que pueden traer la lista
/// de miembros de la guild (tecla G) y los avisos de conexión / desconexión. Sirve para descubrir los parámetros
/// antes de escribir un lector de verdad; no interpreta nada ni manda nada a internet.
///
/// Se vuelca un mensaje si cumple alguna de estas condiciones:
///  1. su código está en la sección "volcado_guild" de protocol-map.json (candidatos sacados de la lista de SA);
///  2. trae una lista de textos larga (la lista de miembros son decenas de nombres en un solo mensaje);
///  3. su código no lo lee el recolector y menciona un nombre o GUID que ya apareció en una lista larga
///     (así aparece el aviso de "se conectó" aunque venga con un código que no está en los candidatos).
/// </summary>
public sealed class GuildDump
{
    private const int MaxItems = 400;
    private const int MaxText = 200;
    private const int GuidLength = 16;

    private readonly ProtocolMap _map;
    private readonly Action<string> _write;
    private readonly Func<DateTime> _clock;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _guids = new();

    public GuildDump(ProtocolMap map, Action<string> write, Func<DateTime>? clock = null)
    {
        _map = map;
        _write = write;
        _clock = clock ?? (() => DateTime.Now);
    }

    /// <summary>Cuántos mensajes se volcaron.</summary>
    public int Count { get; private set; }

    /// <summary>Nombres aprendidos de las listas largas (para la condición 3).</summary>
    public int KnownNames => _names.Count;

    public void OnMessage(PhotonMessage m)
    {
        var codeParam = m.Kind == PhotonMessageKind.Event ? _map.EventCodeParam : _map.OperationCodeParam;
        short? code = m.Parameters.TryGetValue(codeParam, out var cv) && Params.ToLong(cv) is long l && l is >= short.MinValue and <= short.MaxValue
            ? (short)l
            : null;

        string? reason = null;
        var candidates = m.Kind == PhotonMessageKind.Event ? _map.DumpEventCodes : _map.DumpOperationCodes;
        if (code is short c && candidates.Contains(c)) reason = "candidato";

        var longLists = m.Parameters.Values.Where(IsLongTextList).ToList();
        if (reason == null && longLists.Count > 0) reason = "lista larga";

        if (reason == null && _names.Count > 0 && !IsKnownCode(m.Kind, code) && Mentions(m.Parameters.Values))
        {
            reason = "menciona a un miembro";
        }
        if (reason == null) return;

        // se aprende de las listas largas para reconocer después los avisos sueltos de cada miembro
        foreach (var list in longLists) foreach (var s in Strings(list)) if (s.Length > 0) _names.Add(s);
        if (longLists.Count > 0)
        {
            foreach (var v in m.Parameters.Values) foreach (var g in Guids(v)) _guids.Add(g);
        }

        Count++;
        var name = code is short cc ? (m.Kind == PhotonMessageKind.Event ? _map.EventByCode(cc) : _map.OperationByCode(cc))?.Name : null;
        var sb = new StringBuilder();
        sb.Append(_clock().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
          .Append(' ').Append(Kind(m.Kind)).Append(' ').Append(code?.ToString(CultureInfo.InvariantCulture) ?? "?");
        if (name != null) sb.Append(" (").Append(name).Append(')');
        if (m.Kind == PhotonMessageKind.Response && m.ReturnCode != 0) sb.Append(" retorno=").Append(m.ReturnCode);
        sb.Append(" [").Append(reason).Append(']');
        foreach (var kv in m.Parameters.OrderBy(kv => kv.Key))
        {
            if (kv.Key == codeParam) continue;
            sb.Append("\n    ").Append(kv.Key).Append(" = ");
            Format(sb, kv.Value, 0);
        }
        _write(sb.ToString());
    }

    private static string Kind(PhotonMessageKind k) => k switch
    {
        PhotonMessageKind.Event => "Evento",
        PhotonMessageKind.Request => "Pedido",
        PhotonMessageKind.Response => "Respuesta",
        _ => k.ToString()
    };

    private bool IsKnownCode(PhotonMessageKind kind, short? code) => code is short c && kind switch
    {
        PhotonMessageKind.Event => _map.EventByCode(c) != null,
        _ => _map.OperationByCode(c) != null
    };

    private bool IsLongTextList(object? v) => v is not string && v is IEnumerable e && Strings(e).Count() >= _map.DumpMinTextList;

    private static IEnumerable<string> Strings(object? v) =>
        v is IEnumerable e and not string ? e.Cast<object?>().OfType<string>() : Enumerable.Empty<string>();

    private static IEnumerable<Guid> Guids(object? v)
    {
        if (v is byte[] b && b.Length > 0 && b.Length % GuidLength == 0)
        {
            for (int i = 0; i < b.Length; i += GuidLength) yield return new Guid(b.AsSpan(i, GuidLength));
        }
        else if (v is IEnumerable e and not string and not byte[])
        {
            foreach (var x in e) if (x is byte[] { Length: GuidLength } g) yield return new Guid(g);
        }
    }

    private bool Mentions(IEnumerable<object?> values)
    {
        foreach (var v in values)
        {
            if (v is string s && _names.Contains(s)) return true;
            if (Strings(v).Any(_names.Contains)) return true;
            if (_guids.Count > 0 && Guids(v).Any(_guids.Contains)) return true;
        }
        return false;
    }

    private static void Format(StringBuilder sb, object? v, int depth)
    {
        switch (v)
        {
            case null: sb.Append("null"); return;
            case string s:
                sb.Append('"').Append(s.Length > MaxText ? s[..MaxText] + "…" : s).Append('"');
                return;
            case bool b: sb.Append(b ? "true" : "false"); return;
            case float f: sb.Append(f.ToString("R", CultureInfo.InvariantCulture)).Append('f'); return;
            case double d: sb.Append(d.ToString("R", CultureInfo.InvariantCulture)).Append('d'); return;
            case byte[] bytes:
                sb.Append("byte[").Append(bytes.Length).Append(']');
                if (bytes.Length == GuidLength) sb.Append(" guid ").Append(new Guid(bytes));
                else sb.Append(' ').Append(Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 64)))).Append(bytes.Length > 64 ? "…" : "");
                return;
            case PhotonCustomType custom:
                sb.Append("custom(").Append(custom.TypeCode).Append(") ");
                Format(sb, custom.Data, depth + 1);
                return;
            case IDictionary dict:
                if (depth > 3) { sb.Append("{…}"); return; }
                sb.Append('{');
                int k = 0;
                foreach (DictionaryEntry de in dict)
                {
                    if (k++ >= MaxItems) { sb.Append(", …"); break; }
                    if (k > 1) sb.Append(", ");
                    Format(sb, de.Key, depth + 1);
                    sb.Append(": ");
                    Format(sb, de.Value, depth + 1);
                }
                sb.Append('}');
                return;
            case IEnumerable list:
                var items = list.Cast<object?>().ToList();
                sb.Append(v.GetType().GetElementType()?.Name ?? "lista").Append('[').Append(items.Count).Append("] [");
                if (depth > 3) { sb.Append("…]"); return; }
                for (int i = 0; i < items.Count && i < MaxItems; i++)
                {
                    if (i > 0) sb.Append(", ");
                    Format(sb, items[i], depth + 1);
                }
                if (items.Count > MaxItems) sb.Append(", …");
                sb.Append(']');
                return;
            default:
                sb.Append(v.GetType().Name).Append(':').Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
        }
    }
}
