namespace Clippy;

/// <summary>
/// High-efficiency, low-fragmentation buffer pool for elementary-stream packets.
///
/// Unlike <see cref="System.Buffers.ArrayPool{T}.Shared"/> which rounds all allocations up to the
/// next power of 2 (causing ~40-50% memory waste on average and holding un-reclaimable thread-local caches),
/// this pool uses fine-grained buckets:
///  - 512 B steps up to 4 KB
///  - 4 KB steps up to 64 KB
///  - 16 KB steps up to 512 KB
///  - 64 KB steps up to 2 MB
///  - 256 KB steps up to 16 MB
///
/// Average slack is below 3%. All cached arrays can be reclaimed at any time via <see cref="Trim"/>.
/// </summary>
internal static class PacketBufferPool
{
    private const int BucketCount = 131;
    // Spare arrays are separate from live replay packets. Keep the count and stacks under
    // one short lock so Trim can race with both encoders and the Hybrid spool writers.
    internal const int MaxCachedBytes = 16 * 1024 * 1024;
    private static readonly Stack<byte[]>[] Buckets = new Stack<byte[]>[BucketCount];
    private static int cachedBytes;
    private static PoolCounters counters;

    // Lifetime counters, including across trims. Bucket ranges use array length, not payload.
    internal struct PoolCounters
    {
        internal long Rents, Hits, AllocatedBytes;
        internal long Small, Medium, BigRents;
        internal long Large, VeryLarge;
        internal long Returns, CachedReturns;

        internal void Rent(int size, bool hit)
        {
            Rents++;
            if (size <= 4096) Small++;
            else if (size <= 65536) Medium++;
            else if (size > 524288) BigRents++;

            if (hit)
            {
                Hits++;
                return;
            }
            AllocatedBytes += size;
            // Count requests above these thresholds, without assuming GC heap placement.
            if (size >= 85000) Large++;
            if (size > 524288) VeryLarge++;
        }
    }

    internal static PoolCounters Profile
    {
        get { lock (Buckets) return counters; }
    }

    internal static int CachedBytes
    {
        get { lock (Buckets) return cachedBytes; }
    }

    static PacketBufferPool()
    {
        for (var i = 0; i < BucketCount; i++)
        {
            Buckets[i] = new Stack<byte[]>();
        }
    }

    /// <summary>
    /// Rents a buffer of at least <paramref name="minLength"/> bytes.
    /// </summary>
    public static byte[] Rent(int minLength)
    {
        if (minLength <= 0)
            minLength = 512;

        var (bucketIndex, bucketSize) = GetBucketIndexAndSize(minLength);
        lock (Buckets)
        {
            if (bucketIndex >= 0 && Buckets[bucketIndex].TryPop(out var rented))
            {
                cachedBytes -= rented.Length;
                if (ReplayProfile.Enabled) counters.Rent(bucketSize, hit: true);
                return rented;
            }
            if (ReplayProfile.Enabled) counters.Rent(bucketSize, hit: false);
        }

        return new byte[bucketSize];
    }

    /// <summary>
    /// Returns a buffer to the pool if it matches a bucket size and the bucket is not full.
    /// </summary>
    public static void Return(byte[]? buffer)
    {
        if (buffer is null)
            return;

        var (bucketIndex, bucketSize) = GetBucketIndexAndSize(buffer.Length);
        if (bucketIndex < 0 || buffer.Length != bucketSize)
            return;

        var maxCount = bucketIndex switch
        {
            < 8 => 64,   // small <= 4 KB: up to 64 buffers
            < 23 => 128, // room for a two-second GOP at 60 fps, still subject to the byte limit
            < 51 => 16,  // large <= 512 KB: up to 16 buffers
            _ => 8       // very large > 512 KB: up to 8 buffers
        };

        lock (Buckets)
        {
            // Only arrays eligible for caching reach this point.
            if (ReplayProfile.Enabled) counters.Returns++;
            if (cachedBytes + buffer.Length > MaxCachedBytes || Buckets[bucketIndex].Count >= maxCount)
                return;
            Buckets[bucketIndex].Push(buffer);
            cachedBytes += buffer.Length;
            if (ReplayProfile.Enabled) counters.CachedReturns++;
        }
    }

    /// <summary>
    /// Drops all cached buffers from all buckets, allowing the GC to reclaim them.
    /// </summary>
    public static void Trim()
    {
        lock (Buckets)
        {
            foreach (var bucket in Buckets)
                bucket.Clear();
            cachedBytes = 0;
        }
    }

    private static (int Index, int Size) GetBucketIndexAndSize(int length)
    {
        if (length <= 512)
            return (0, 512);

        if (length <= 4096)
        {
            var idx = (length - 1) / 512;
            return (idx, (idx + 1) * 512);
        }

        if (length <= 65536)
        {
            var idx = 8 + (length - 4097) / 4096;
            return (idx, 4096 + (idx - 7) * 4096);
        }

        if (length <= 524288)
        {
            var idx = 23 + (length - 65537) / 16384;
            return (idx, 65536 + (idx - 22) * 16384);
        }

        if (length <= 2097152)
        {
            var idx = 51 + (length - 524289) / 65536;
            return (idx, 524288 + (idx - 50) * 65536);
        }

        if (length <= 16777216)
        {
            var idx = 75 + (length - 2097153) / 262144;
            return (idx, 2097152 + (idx - 74) * 262144);
        }

        return (-1, length);
    }
}
