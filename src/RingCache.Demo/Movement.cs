using RingCache.Core;

namespace RingCache.Demo;

/// <param name="Unrelated">Keys that moved between two nodes that were there before and after. The ring's promise is that this is zero.</param>
public sealed record Moved(int Keys, int Unrelated);

/// <summary>Counts how many of a list of keys change owner when the set of nodes changes.</summary>
public static class Movement
{
    public static Moved WithRing(IReadOnlyList<string> keys, IEnumerable<string> before, IEnumerable<string> after)
    {
        var (old, next) = (new HashRing(before), new HashRing(after));
        return Count(keys, old.Nodes, next.Nodes, old.OwnerOf, next.OwnerOf);
    }

    /// <summary>The usual shortcut, for comparison: the same hash, but owner = hash % number of nodes.</summary>
    public static Moved WithModulo(IReadOnlyList<string> keys, IEnumerable<string> before, IEnumerable<string> after)
    {
        string[] old = [.. before.Order(StringComparer.Ordinal)];
        string[] next = [.. after.Order(StringComparer.Ordinal)];
        return Count(keys, old, next, key => ByModulo(key, old), key => ByModulo(key, next));
    }

    private static string ByModulo(string key, string[] nodes) => nodes[(int)(StableHash.Of(key) % (ulong)nodes.Length)];

    private static Moved Count(
        IReadOnlyList<string> keys,
        IReadOnlyList<string> before,
        IReadOnlyList<string> after,
        Func<string, string> oldOwner,
        Func<string, string> newOwner)
    {
        var (moved, unrelated) = (0, 0);
        foreach (var key in keys)
        {
            var (from, to) = (oldOwner(key), newOwner(key));
            if (from != to)
            {
                moved++;
                if (after.Contains(from) && before.Contains(to))
                {
                    unrelated++;
                }
            }
        }

        return new Moved(moved, unrelated);
    }
}
