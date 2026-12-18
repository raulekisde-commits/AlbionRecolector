using System.Collections;

namespace AlbionRecolector.Protocol;

/// <summary>
/// Lectura tolerante de parámetros Photon: el mismo dato puede llegar como byte, short, int o long,
/// y las listas como arreglos tipados o como object[], según cómo lo serializó el servidor.
/// </summary>
public static class Params
{
    private const int GuidLength = 16;

    public static long? Long(this IReadOnlyDictionary<byte, object?> p, byte key) =>
        p.TryGetValue(key, out var v) ? ToLong(v) : null;

    public static int? Int(this IReadOnlyDictionary<byte, object?> p, byte key) =>
        p.TryGetValue(key, out var v) && ToLong(v) is long l ? (int)l : null;

    public static string? String(this IReadOnlyDictionary<byte, object?> p, byte key) =>
        p.TryGetValue(key, out var v) && v is string s ? s : null;

    public static bool Bool(this IReadOnlyDictionary<byte, object?> p, byte key) =>
        p.TryGetValue(key, out var v) && (v is true || (v is not bool and not null && ToLong(v) is long l && l != 0));

    public static Guid? Guid(this IReadOnlyDictionary<byte, object?> p, byte key) =>
        p.TryGetValue(key, out var v) ? ToGuid(v) : null;

    public static long? ToLong(object? v) => v switch
    {
        byte b => b,
        sbyte sb => sb,
        short s => s,
        ushort us => us,
        int i => i,
        uint ui => ui,
        long l => l,
        ulong ul when ul <= long.MaxValue => (long)ul,
        float f => (long)f,
        double d => (long)d,
        _ => null
    };

    public static Guid? ToGuid(object? v)
    {
        byte[]? bytes = v switch
        {
            byte[] b => b,
            IEnumerable e and not string => e.Cast<object?>().Select(x => ToLong(x) is long l ? unchecked((byte)l) : (byte)0).ToArray(),
            _ => null
        };
        return bytes is { Length: GuidLength } ? new Guid(bytes) : null;
    }

    /// <summary>Lista de números (int[], short[], long[], byte[] u object[]).</summary>
    public static List<long> LongList(this IReadOnlyDictionary<byte, object?> p, byte key)
    {
        if (!p.TryGetValue(key, out var v) || v is null || v is string) return new();
        return v switch
        {
            long[] a => a.ToList(),
            int[] a => a.Select(x => (long)x).ToList(),
            short[] a => a.Select(x => (long)x).ToList(),
            byte[] a => a.Select(x => (long)x).ToList(),
            IEnumerable e => e.Cast<object?>().Select(x => ToLong(x) ?? 0).ToList(),
            _ => new()
        };
    }

    /// <summary>Lista de booleanos (bool[] u object[]).</summary>
    public static List<bool> BoolList(this IReadOnlyDictionary<byte, object?> p, byte key)
    {
        if (!p.TryGetValue(key, out var v) || v is null || v is string) return new();
        return v switch
        {
            bool[] a => a.ToList(),
            IEnumerable e => e.Cast<object?>().Select(x => x is true || (x is not bool && ToLong(x) is long l && l != 0)).ToList(),
            _ => new()
        };
    }

    public static List<string> StringList(this IReadOnlyDictionary<byte, object?> p, byte key)
    {
        if (!p.TryGetValue(key, out var v) || v is null) return new();
        return v switch
        {
            string s => new() { s },
            string[] a => a.ToList(),
            IEnumerable e => e.Cast<object?>().Select(x => x?.ToString() ?? string.Empty).ToList(),
            _ => new()
        };
    }

    /// <summary>Lista de GUIDs: un byte[] con varios GUIDs pegados, o un arreglo de byte[].</summary>
    public static List<Guid> GuidList(this IReadOnlyDictionary<byte, object?> p, byte key)
    {
        var result = new List<Guid>();
        if (!p.TryGetValue(key, out var v) || v is null) return result;
        if (v is byte[] bytes)
        {
            for (int i = 0; i + GuidLength <= bytes.Length; i += GuidLength)
            {
                result.Add(new Guid(bytes.AsSpan(i, GuidLength)));
            }
            return result;
        }
        if (v is IEnumerable e)
        {
            foreach (var x in e)
            {
                if (ToGuid(x) is Guid g) result.Add(g);
            }
        }
        return result;
    }
}
