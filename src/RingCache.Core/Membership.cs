namespace RingCache.Core;

public sealed record Peer(string Id, Uri Url);

/// <summary>
/// One numbered list of the nodes in the cluster and the ring built from it. Nodes with the same version agree on the
/// owner of every key. Nothing here makes nodes agree: whoever changes the cluster sends the new list to each node.
/// </summary>
public sealed class Membership
{
    public static readonly Membership None = new(0, []);

    private readonly Dictionary<string, Peer> _peers;

    public Membership(long version, IEnumerable<Peer> peers)
    {
        Version = version;
        _peers = peers.ToDictionary(peer => peer.Id, StringComparer.Ordinal);
        Ring = _peers.Count == 0 ? HashRing.Empty : new HashRing(_peers.Keys);
    }

    public long Version { get; }

    public HashRing Ring { get; }

    public IEnumerable<Peer> Peers => _peers.Values.OrderBy(peer => peer.Id, StringComparer.Ordinal);

    public Peer this[string id] => _peers[id];

    public bool Contains(string id) => _peers.ContainsKey(id);

    public bool SamePeersAs(Membership other) => Peers.SequenceEqual(other.Peers);
}
