namespace RingCache.Core;

/// <summary>
/// Estimates how often each key was requested lately, in a fixed amount of memory (a count-min sketch). The estimate is
/// never too low within a window but can be too high when keys share counters. All counters are halved each window, so
/// old popularity fades.
/// </summary>
public sealed class PopularityCounter(TimeSpan window)
{
    private const int Width = 4096; // A power of two.
    private const int Rows = 4;

    private readonly object _gate = new();
    private readonly int[] _counts = new int[Width * Rows];
    private TimeSpan? _nextHalving;

    public int Record(string key, TimeSpan now)
    {
        lock (_gate)
        {
            Fade(now);
            var estimate = int.MaxValue;
            foreach (var slot in SlotsOf(key))
            {
                if (_counts[slot] < int.MaxValue)
                {
                    _counts[slot]++;
                }

                estimate = Math.Min(estimate, _counts[slot]);
            }

            return estimate;
        }
    }

    public int Estimate(string key, TimeSpan now)
    {
        lock (_gate)
        {
            Fade(now);
            return SlotsOf(key).Min(slot => _counts[slot]);
        }
    }

    private static int[] SlotsOf(string key)
    {
        // Four independent 12-bit pieces of one 64-bit hash.
        var hash = StableHash.Of(key);
        var slots = new int[Rows];
        for (var row = 0; row < Rows; row++)
        {
            slots[row] = (row * Width) + (int)((hash >> (row * 12)) & (Width - 1));
        }

        return slots;
    }

    private void Fade(TimeSpan now)
    {
        var due = _nextHalving ??= now + window;
        if (now < due)
        {
            return;
        }

        var windows = 1 + ((now - due).Ticks / window.Ticks);
        var shift = (int)Math.Min(windows, 31);
        for (var i = 0; i < _counts.Length; i++)
        {
            _counts[i] >>= shift;
        }

        _nextHalving = due + (window * windows);
    }
}
