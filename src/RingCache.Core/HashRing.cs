namespace RingCache.Core;

/// <summary>A stretch of the ring that belongs to one node: positions after <c>From</c>, up to and including <c>To</c>.</summary>
public readonly record struct RingArc(ulong From, ulong To, string Node);

/// <summary>
/// Consistent hashing. Each node is placed on a circle of 2^64 positions at many points, its virtual nodes. A key
/// belongs to the first point at or after the key's own position, going round to the start if there is none.
///
/// Adding a node only adds points, so a key either keeps its owner or moves to the new node. Removing a node only takes
/// its points away, so only keys that it owned move.
///
/// A ring never changes after it is built. Its content depends only on the set of node ids, not on their order.
/// </summary>
public sealed class HashRing
{
    /// <summary>
    /// Points per node. All nodes must use the same number, so it is a constant and not a setting.
    /// The measurements behind it are in docs/adr/0001.
    /// </summary>
    public const int DefaultVirtualNodes = 256;

    public static readonly HashRing Empty = new([]);

    private readonly ulong[] _positions;
    private readonly string[] _owners;

    public HashRing(IEnumerable<string> nodes, int virtualNodes = DefaultVirtualNodes)
        : this(nodes, virtualNodes, StableHash.Of)
    {
    }

    /// <summary>For tests that need two points in the same place.</summary>
    internal HashRing(IEnumerable<string> nodes, int virtualNodes, Func<string, ulong> hash)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(virtualNodes, 1);
        Nodes = [.. nodes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

        // If two nodes have a point at the same position, the smaller id wins on every machine.
        var points = Nodes
            .SelectMany(node => Enumerable.Range(0, virtualNodes).Select(i => (Position: hash($"{node}#{i}"), Node: node)))
            .GroupBy(point => point.Position)
            .Select(same => same.MinBy(point => point.Node, StringComparer.Ordinal))
            .OrderBy(point => point.Position)
            .ToList();
        _positions = [.. points.Select(point => point.Position)];
        _owners = [.. points.Select(point => point.Node)];
    }

    /// <summary>The node ids, sorted.</summary>
    public IReadOnlyList<string> Nodes { get; }

    public bool IsEmpty => Nodes.Count == 0;

    public string OwnerOf(string key) => OwnerAt(StableHash.Of(key));

    public string OwnerAt(ulong position)
    {
        if (IsEmpty)
        {
            throw new InvalidOperationException("The ring has no nodes.");
        }

        var found = Array.BinarySearch(_positions, position);
        var index = found >= 0 ? found : ~found;
        return _owners[index == _positions.Length ? 0 : index];
    }

    /// <summary>The ring as arcs, for drawing. The last arc passes zero, so its <c>From</c> is larger than its <c>To</c>.</summary>
    public IEnumerable<RingArc> Arcs()
    {
        for (var i = 0; i < _positions.Length; i++)
        {
            yield return new RingArc(_positions[(i == 0 ? _positions.Length : i) - 1], _positions[i], _owners[i]);
        }
    }

    /// <summary>The part of all possible positions that belongs to <paramref name="node"/>, from 0 to 1.</summary>
    public double ShareOf(string node)
    {
        if (Nodes.Count == 1)
        {
            return Nodes[0] == node ? 1 : 0;
        }

        // Unsigned subtraction gives the right length for the arc that passes zero too.
        return Arcs().Where(arc => arc.Node == node).Sum(arc => (double)unchecked(arc.To - arc.From)) / Math.Pow(2, 64);
    }
}
