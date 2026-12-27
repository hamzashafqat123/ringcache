namespace RingCache.Core;

/// <summary>What a source or an owner says about a key. A missing key has no value.</summary>
public readonly record struct SourceReply(ReadOnlyMemory<byte>? Value);

/// <summary>The slow system behind the cache. Any exception counts as a failed load. An implementation must
/// stop working when it is cancelled; the cache stops waiting for it at that moment.</summary>
public interface ISource
{
    Task<SourceReply> LoadAsync(string key, CancellationToken cancellation);
}

/// <summary>An owner's answer, and how much longer that owner will keep the value.</summary>
public readonly record struct PeerReply(ReadOnlyMemory<byte>? Value, TimeSpan FreshFor);

public interface IPeerClient
{
    /// <exception cref="LoadFailedException">The owner answered that its load failed. Asking the source again would not help.</exception>
    /// <exception cref="PeerUnavailableException">The owner gave no usable answer.</exception>
    Task<PeerReply> GetAsync(Peer peer, string key, CancellationToken cancellation);

    /// <exception cref="PeerUnavailableException">The peer did not confirm.</exception>
    Task InvalidateAsync(Peer peer, string key, CancellationToken cancellation);
}

/// <summary>The source could not be read. Every caller waiting for that load gets this. It is never cached.</summary>
public sealed class LoadFailedException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PeerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>This node has not been told who is in the cluster.</summary>
public sealed class NoMembersException() : Exception("This node has not been given a list of nodes yet.");

/// <summary>Where a reply came from.</summary>
public enum ReplyVia
{
    /// <summary>This node's main cache.</summary>
    Hit,

    /// <summary>This node's small cache of keys that belong to others.</summary>
    Hot,

    /// <summary>This node owns the key and waited for a load.</summary>
    Load,

    /// <summary>The owner answered over the network.</summary>
    Owner,

    /// <summary>The owner did not answer, so this node loaded the value itself.</summary>
    Fallback,
}

/// <param name="Value">Null if the source has no such key.</param>
/// <param name="ExpiresAt">On the clock of the node that returned this reply.</param>
public sealed record CacheReply(ReadOnlyMemory<byte>? Value, ReplyVia Via, TimeSpan ExpiresAt);

/// <param name="Unreachable">Nodes that did not confirm. They can serve the old value until it expires.</param>
public sealed record InvalidationResult(IReadOnlyList<string> Confirmed, IReadOnlyList<string> Unreachable);

public sealed record NodeStats(
    long Requests,
    long PeerRequests,
    long Hits,
    long HotHits,
    long SourceLoads,
    long FailedLoads,
    long LoadsForOthers,
    long PeerFailures,
    int Waiting,
    LruStats Main,
    LruStats Hot);
