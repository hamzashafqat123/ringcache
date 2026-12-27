namespace RingCache.Core;

public readonly record struct CacheEntry(ReadOnlyMemory<byte> Value, TimeSpan ExpiresAt);

public readonly record struct LruStats(int Entries, long Bytes, long CapacityBytes, long Evictions);

/// <summary>
/// Keeps the most recently used entries within a number of bytes. An expired entry is never returned; it is removed when
/// someone asks for it or when it reaches the end of the queue. The caller passes the time in, so this class has no clock.
/// </summary>
public sealed class LruCache(long capacityBytes)
{
    /// <summary>
    /// Charged per entry for the dictionary slot, the list node and the object headers. An estimate, so the process uses
    /// somewhat more or less memory than the limit.
    /// </summary>
    public const int EntryOverheadBytes = 160;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Item>> _index = new(StringComparer.Ordinal);
    private readonly LinkedList<Item> _byUse = new(); // Most recently used first.
    private long _bytes;
    private long _evictions;

    public LruStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new LruStats(_index.Count, _bytes, capacityBytes, _evictions);
            }
        }
    }

    // A .NET string takes two bytes per character.
    public static long CostOf(string key, ReadOnlyMemory<byte> value) =>
        EntryOverheadBytes + ((long)key.Length * sizeof(char)) + value.Length;

    public CacheEntry? Find(string key, TimeSpan now)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var node))
            {
                return null;
            }

            if (node.Value.Entry.ExpiresAt <= now)
            {
                Unlink(node);
                return null;
            }

            _byUse.Remove(node);
            _byUse.AddFirst(node);
            return node.Value.Entry;
        }
    }

    /// <summary>Stores or replaces an entry. Returns false if it is larger than the whole cache and was not kept.</summary>
    public bool Store(string key, CacheEntry entry)
    {
        var cost = CostOf(key, entry.Value);
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var old))
            {
                Unlink(old);
            }

            if (cost > capacityBytes)
            {
                return false;
            }

            while (_bytes + cost > capacityBytes)
            {
                Unlink(_byUse.Last!);
                _evictions++;
            }

            _index[key] = _byUse.AddFirst(new Item(key, entry, cost));
            _bytes += cost;
            return true;
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var node))
            {
                Unlink(node);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _index.Clear();
            _byUse.Clear();
            _bytes = 0;
        }
    }

    private void Unlink(LinkedListNode<Item> node)
    {
        _byUse.Remove(node);
        _index.Remove(node.Value.Key);
        _bytes -= node.Value.Cost;
    }

    private readonly record struct Item(string Key, CacheEntry Entry, long Cost);
}
