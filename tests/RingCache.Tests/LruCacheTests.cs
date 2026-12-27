using RingCache.Core;

namespace RingCache.Tests;

public sealed class LruCacheTests
{
    private static readonly TimeSpan Later = TimeSpan.FromHours(1);

    [Fact]
    public void It_behaves_like_a_simple_list_under_random_use()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var capacity = random.Next(0, 3000);
            var cache = new LruCache(capacity);
            var model = new List<(string Key, byte[] Value, TimeSpan Expires)>(); // Most recently used first.
            var now = TimeSpan.Zero;
            for (var step = 0; step < 300; step++)
            {
                now += TimeSpan.FromSeconds(random.Next(3));
                var key = $"k{random.Next(20)}";
                var known = model.FindIndex(e => e.Key == key);
                switch (random.Next(10))
                {
                    case < 5:
                        var value = new byte[random.Next(600)];
                        var expires = now + TimeSpan.FromSeconds(random.Next(1, 40));
                        cache.Store(key, new CacheEntry(value, expires));
                        if (known >= 0)
                        {
                            model.RemoveAt(known);
                        }

                        if (LruCache.CostOf(key, value) <= capacity)
                        {
                            model.Insert(0, (key, value, expires));
                            while (model.Sum(e => LruCache.CostOf(e.Key, e.Value)) > capacity)
                            {
                                model.RemoveAt(model.Count - 1);
                            }
                        }

                        break;
                    case < 9:
                        var found = cache.Find(key, now);
                        if (known >= 0 && model[known].Expires <= now)
                        {
                            model.RemoveAt(known);
                            known = -1;
                        }

                        Assert.Equal(known >= 0, found is not null);
                        if (known >= 0)
                        {
                            var entry = model[known];
                            Assert.True(found!.Value.Value.Equals(new ReadOnlyMemory<byte>(entry.Value)), $"Seed {seed}: wrong value.");
                            model.RemoveAt(known);
                            model.Insert(0, entry);
                        }

                        break;
                    default:
                        cache.Remove(key);
                        if (known >= 0)
                        {
                            model.RemoveAt(known);
                        }

                        break;
                }

                Assert.Equal(model.Count, cache.Stats.Entries);
                Assert.Equal(model.Sum(e => LruCache.CostOf(e.Key, e.Value)), cache.Stats.Bytes);
                Assert.InRange(cache.Stats.Bytes, 0, capacity);
            }
        }
    }

    [Fact]
    public void It_stays_within_its_limit_when_many_threads_write()
    {
        var cache = new LruCache(50_000);

        Parallel.For(0, 4, thread =>
        {
            var random = new Random(thread);
            for (var i = 0; i < 20_000; i++)
            {
                cache.Store($"k{random.Next(500)}", new CacheEntry(new byte[random.Next(400)], Later));
                cache.Find($"k{random.Next(500)}", TimeSpan.Zero);
                Assert.InRange(cache.Stats.Bytes, 0, 50_000);
            }
        });

        cache.Clear();
        Assert.Equal(0, cache.Stats.Bytes);
    }

    [Fact]
    public void A_value_larger_than_the_cache_is_refused_and_replaces_nothing_but_its_own_key()
    {
        var cache = new LruCache(1000);
        cache.Store("other", new CacheEntry(new byte[10], Later));
        cache.Store("big", new CacheEntry(new byte[10], Later));

        Assert.False(cache.Store("big", new CacheEntry(new byte[5000], Later)));

        Assert.Null(cache.Find("big", TimeSpan.Zero));
        Assert.NotNull(cache.Find("other", TimeSpan.Zero));
    }
}
