using System.Collections.Concurrent;

namespace RingCache.Core;

/// <summary>
/// The read path of one node. The rules that matter:
/// <list type="number">
/// <item>Only the owner of a key loads it, and only once at a time.</item>
/// <item>A request travels at most one hop. A node that is asked by another node never asks a third.</item>
/// <item>If the owner gives no answer, this node loads the value itself, within a limit, and keeps it only briefly.
/// If the owner answers that the load failed, that is the answer.</item>
/// <item>No copy outlives the TTL, counted from the start of the load, however many nodes it passed through.</item>
/// </list>
/// </summary>
public sealed class CacheNode
{
    private readonly CacheOptions _options;
    private readonly ISource _source;
    private readonly IPeerClient _peers;
    private readonly TimeProvider _time;
    private readonly long _started;

    private readonly LruCache _main;
    private readonly LruCache _hot;
    private readonly PopularityCounter _popularity;

    // Two separate sets of flights. A load never waits for another node, so a request from a peer can safely wait for a
    // load. If it could also join a fetch, two nodes that each think the other is the owner would wait for each other.
    private readonly SingleFlight<CacheReply> _loads = new();
    private readonly SingleFlight<CacheReply> _fetches = new();

    private readonly SemaphoreSlim _fallbackSlots;
    private readonly ConcurrentDictionary<string, TimeSpan> _avoidUntil = new(StringComparer.Ordinal);

    // Makes "is this flight still wanted? then store" one step against an invalidation or a membership change.
    private readonly object _storeGate = new();
    private volatile Membership _members = Membership.None;

    private long _requests, _peerRequests, _hits, _hotHits, _sourceLoads, _failedLoads, _loadsForOthers, _peerFailures;

    public CacheNode(string id, CacheOptions options, ISource source, IPeerClient peers, TimeProvider? time = null)
    {
        Id = id;
        _options = options.Validated();
        _source = source;
        _peers = peers;
        _time = time ?? TimeProvider.System;
        _started = _time.GetTimestamp();
        _main = new LruCache(options.MainBytes);
        _hot = new LruCache(options.HotBytes);
        _popularity = new PopularityCounter(options.PopularityWindow);
        _fallbackSlots = new SemaphoreSlim(options.MaxFallbackLoads);
    }

    public string Id { get; }

    public Membership Members => _members;

    /// <summary>
    /// For tests. Runs between not finding a key and joining a flight, a gap of nanoseconds in which that flight can end.
    /// </summary>
    internal Action AfterMiss { get; set; } = () => { };

    /// <summary>Time since this node started, on a clock that never goes back.</summary>
    public TimeSpan Now => _time.GetElapsedTime(_started);

    public NodeStats Stats => new(
        Interlocked.Read(ref _requests),
        Interlocked.Read(ref _peerRequests),
        Interlocked.Read(ref _hits),
        Interlocked.Read(ref _hotHits),
        Interlocked.Read(ref _sourceLoads),
        Interlocked.Read(ref _failedLoads),
        Interlocked.Read(ref _loadsForOthers),
        Interlocked.Read(ref _peerFailures),
        _loads.Waiting + _fetches.Waiting,
        _main.Stats,
        _hot.Stats);

    /// <summary>Answers a client. Any node can be asked for any key.</summary>
    /// <exception cref="LoadFailedException">The source could not be read.</exception>
    public async Task<CacheReply> GetAsync(string key, CancellationToken caller = default)
    {
        var members = _members;
        if (members.Ring.IsEmpty)
        {
            throw new NoMembersException();
        }

        Interlocked.Increment(ref _requests);
        var mine = members.Ring.OwnerOf(key) == Id;
        if (!mine)
        {
            _popularity.Record(key, Now);
        }

        if (FindHere(key) is { } stored)
        {
            return stored;
        }

        AfterMiss();
        return await (mine
            ? LoadAsync(key, caller)
            : _fetches.RunAsync(key, flight => FetchAsync(key, flight), caller)).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers another node. This never asks a third node, even if this node thinks the key belongs elsewhere. That keeps
    /// a request to one hop while nodes disagree about who is in the cluster.
    /// </summary>
    public async Task<CacheReply> GetForPeerAsync(string key, CancellationToken caller = default)
    {
        Interlocked.Increment(ref _peerRequests);
        return FindHere(key) ?? await LoadAsync(key, caller).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes every node drop its copy. The owner goes first: once it has dropped the value, no other node can fetch the
    /// old one from it, so the second round cannot leave a fresh copy of old data behind.
    /// </summary>
    public async Task<InvalidationResult> InvalidateAsync(string key)
    {
        var members = _members;
        if (members.Ring.IsEmpty)
        {
            throw new NoMembersException();
        }

        var owner = members.Ring.OwnerOf(key);
        var answers = new List<(string Id, bool Confirmed)> { await TellAsync(members[owner], key).ConfigureAwait(false) };
        answers.AddRange(await Task.WhenAll(
            members.Peers.Where(peer => peer.Id != owner).Select(peer => TellAsync(peer, key))).ConfigureAwait(false));

        if (!members.Contains(Id))
        {
            InvalidateHere(key); // It keeps no values, but a request it is still waiting for may bring the old one.
        }

        return new InvalidationResult(
            [.. answers.Where(a => a.Confirmed).Select(a => a.Id).Order(StringComparer.Ordinal)],
            [.. answers.Where(a => !a.Confirmed).Select(a => a.Id).Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// Drops this node's copies. A load that is running now may have read the old value, so its result goes to the
    /// callers already waiting but is not kept.
    /// </summary>
    public void InvalidateHere(string key)
    {
        lock (_storeGate)
        {
            _loads.Forget(key);
            _fetches.Forget(key);
            _main.Remove(key);
            _hot.Remove(key);
        }
    }

    /// <summary>Switches to a newer list of nodes. Returns false if this node already has a newer or a different one.</summary>
    public bool Apply(Membership next)
    {
        lock (_storeGate)
        {
            var current = _members;
            if (next.Version <= current.Version)
            {
                return next.Version == current.Version && next.SamePeersAs(current);
            }

            // Nodes send invalidations only to members. A node that was out, or that missed a list and so cannot know
            // whether it was out, may hold values that were invalidated in the meantime.
            if (!current.Contains(Id) || !next.Contains(Id) || next.Version != current.Version + 1)
            {
                _loads.ForgetAll();
                _fetches.ForgetAll();
                _main.Clear();
                _hot.Clear();
            }

            _avoidUntil.Clear();
            _members = next;
            return true;
        }
    }

    private CacheReply? FindHere(string key)
    {
        var now = Now;
        if (_main.Find(key, now) is { } entry)
        {
            Interlocked.Increment(ref _hits);
            return new CacheReply(entry.Value, ReplyVia.Hit, entry.ExpiresAt);
        }

        if (_hot.Find(key, now) is { } copy)
        {
            Interlocked.Increment(ref _hotHits);
            return new CacheReply(copy.Value, ReplyVia.Hot, copy.ExpiresAt);
        }

        return null;
    }

    private Task<CacheReply> LoadAsync(string key, CancellationToken caller) =>
        _loads.RunAsync(key, flight => LoadFromSourceAsync(key, flight), caller);

    /// <summary>Runs once per key at a time. Reads the source and stores the value before anyone sees it.</summary>
    private async Task<CacheReply> LoadFromSourceAsync(string key, Flight<CacheReply> flight)
    {
        // A caller can miss the cache, then find that the flight it hoped to join has just ended. It starts this new one,
        // and the value is already here.
        if (FindHere(key) is { } stored)
        {
            return stored;
        }

        var mine = IsMine(key);
        using var limit = new CancellationTokenSource(_options.LoadTimeout, _time);
        var hasSlot = false;
        try
        {
            if (!mine)
            {
                await _fallbackSlots.WaitAsync(limit.Token).ConfigureAwait(false);
                hasSlot = true;
                Interlocked.Increment(ref _loadsForOthers);
            }

            var began = Now;
            Interlocked.Increment(ref _sourceLoads);
            var reply = await _source.LoadAsync(key, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            var expires = mine
                ? began + (_options.Ttl * (1 - (_options.TtlJitter * Random.Shared.NextDouble())))
                : Earlier(Now + _options.FallbackTtl, began + _options.Ttl);
            Keep(mine ? _main : _hot, key, reply.Value, expires, flight);
            return new CacheReply(reply.Value, ReplyVia.Load, expires);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _failedLoads);
            throw limit.IsCancellationRequested
                ? new LoadFailedException($"Loading '{key}' took longer than {_options.LoadTimeout.TotalSeconds:0.#} s.", e)
                : new LoadFailedException($"Loading '{key}' failed: {e.Message}", e);
        }
        finally
        {
            if (hasSlot)
            {
                _fallbackSlots.Release();
            }
        }
    }

    /// <summary>Runs once per key at a time. Asks the owner, and loads the value here if the owner gives no answer.</summary>
    private async Task<CacheReply> FetchAsync(string key, Flight<CacheReply> flight)
    {
        if (FindHere(key) is { } stored)
        {
            return stored;
        }

        var members = _members;
        var owner = members.Ring.IsEmpty ? Id : members.Ring.OwnerOf(key);
        if (owner == Id)
        {
            return await LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
        }

        if (!IsAvoided(owner))
        {
            var asked = Now;
            using var limit = new CancellationTokenSource(_options.PeerTimeout, _time);
            try
            {
                var reply = await _peers.GetAsync(members[owner], key, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);

                // The owner measured the remaining life after we asked, so counting from the question is never too long.
                var expires = Earlier(Now + _options.HotTtl, asked + reply.FreshFor);
                if (_popularity.Estimate(key, Now) >= _options.HotThreshold)
                {
                    Keep(_hot, key, reply.Value, expires, flight);
                }

                return new CacheReply(reply.Value, ReplyVia.Owner, expires);
            }
            catch (Exception e) when (e is PeerUnavailableException || limit.IsCancellationRequested)
            {
                Interlocked.Increment(ref _peerFailures);
                _avoidUntil[owner] = Now + _options.PeerCooldown;
            }
        }

        var loaded = await LoadAsync(key, CancellationToken.None).ConfigureAwait(false);
        return loaded with { Via = ReplyVia.Fallback };
    }

    private void Keep(LruCache cache, string key, ReadOnlyMemory<byte>? value, TimeSpan expires, Flight<CacheReply> flight)
    {
        if (value is not { } bytes)
        {
            return; // A missing key is not remembered, so a key that is created later is seen at once.
        }

        lock (_storeGate)
        {
            if (!flight.Forgotten && _members.Contains(Id))
            {
                cache.Store(key, new CacheEntry(bytes, expires));
            }
        }
    }

    private bool IsMine(string key)
    {
        var ring = _members.Ring;
        return !ring.IsEmpty && ring.OwnerOf(key) == Id;
    }

    private bool IsAvoided(string peer) => _avoidUntil.TryGetValue(peer, out var until) && Now < until;

    private async Task<(string Id, bool Confirmed)> TellAsync(Peer peer, string key)
    {
        if (peer.Id == Id)
        {
            InvalidateHere(key);
            return (peer.Id, true);
        }

        using var limit = new CancellationTokenSource(_options.PeerTimeout, _time);
        try
        {
            await _peers.InvalidateAsync(peer, key, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return (peer.Id, true);
        }
        catch (Exception e) when (e is PeerUnavailableException || limit.IsCancellationRequested)
        {
            return (peer.Id, false);
        }
    }

    private static TimeSpan Earlier(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
