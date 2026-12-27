using System.Text;

namespace RingCache.Core;

/// <summary>
/// The hash that places keys and nodes on the ring. Every node must compute the same number for the same text, today
/// and after an upgrade. <see cref="string.GetHashCode()"/> cannot be used: .NET seeds it differently in each process.
///
/// The definition is: FNV-1a (64 bit) over the UTF-8 bytes, then the 64-bit finalizer of MurmurHash3. FNV-1a alone
/// leaves similar texts such as "node-1#7" and "node-1#8" close together; the finalizer spreads them over the ring.
/// It is not a cryptographic hash. Someone who can choose keys can aim them at one node.
/// </summary>
public static class StableHash
{
    private const ulong FnvOffset = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    public static ulong Of(string text)
    {
        var size = Encoding.UTF8.GetMaxByteCount(text.Length);
        Span<byte> buffer = size <= 1024 ? stackalloc byte[size] : new byte[size];
        return Mix(Fnv1a(buffer[..Encoding.UTF8.GetBytes(text, buffer)]));
    }

    internal static ulong Fnv1a(ReadOnlySpan<byte> bytes)
    {
        var hash = FnvOffset;
        foreach (var b in bytes)
        {
            hash = unchecked((hash ^ b) * FnvPrime);
        }

        return hash;
    }

    internal static ulong Mix(ulong h)
    {
        unchecked
        {
            h = (h ^ (h >> 33)) * 0xff51afd7ed558ccd;
            h = (h ^ (h >> 33)) * 0xc4ceb9fe1a85ec53;
            return h ^ (h >> 33);
        }
    }
}
