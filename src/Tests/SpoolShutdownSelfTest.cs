namespace Clippy;

internal static class SpoolShutdownSelfTest
{
    internal static string? StalledWriter()
    {
        var dir = Directory.CreateTempSubdirectory("clippy-shutdown-");
        using var writing = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var start = new ManualResetEventSlim();
        PacketBufferPool.Trim();
        // All fit in one bucket. Re-rent every array after shutdown to detect
        // both double returns and lost ownership, including rejected evictions.
        var buffers = Enumerable.Range(0, 32).Select(_ => PacketBufferPool.Rent(512)).ToArray();
        using var spool = new DiskSpooler("video", () =>
        {
            writing.Set();
            resume.Wait(15000);
            return 190;
        }, dir.FullName);
        void Evict(int i) => spool.Evict(new StoredPacket(buffers[i], 1, i, true));

        try
        {
            Evict(0);
            if (!writing.Wait(5000)) return "writer did not start";
            Evict(1);
            var producer = Task.Run(() =>
            {
                start.Wait();
                for (int i = 2; i < buffers.Length - 1; i++)
                {
                    spool.Reset(i - 1);
                    Evict(i);
                }
                spool.Dispose();
            });
            start.Set();
            var before = Environment.TickCount64;
            if (spool.Stop(TimeSpan.FromMilliseconds(100)) || !producer.Wait(4000) || Environment.TickCount64 - before > 5000)
                return "shutdown waited for the blocked writer";
            spool.Dispose();
            if (spool.Profile.Pending != buffers[0].Length || spool.Flush(50) != DiskSpooler.FlushResult.Failed)
                return "shutdown lost the in-flight write or accepted another flush";

            var returned = new HashSet<byte[]>();
            int count = PacketBufferPool.CachedBytes / 512;
            for (int i = 0; i < count; i++)
                if (!returned.Add(PacketBufferPool.Rent(512)) || returned.Contains(buffers[0]))
                    return "a packet was recycled twice or while still in flight";

            resume.Set();
            if (!spool.Stop(TimeSpan.FromSeconds(5)))
                return "writer did not finish its deferred cleanup";
            spool.Dispose();
            Evict(buffers.Length - 1);
            count = PacketBufferPool.CachedBytes / 512;
            for (int i = 0; i < count; i++)
                if (!returned.Add(PacketBufferPool.Rent(512)))
                    return "a packet was returned twice";
            return returned.SetEquals(buffers) && spool.Profile.Pending == 0 && !dir.EnumerateFiles().Any()
                ? null : "shutdown leaked a packet, pending bytes or a segment";
        }
        finally
        {
            resume.Set();
            spool.Dispose();
            if (spool.Stop(TimeSpan.FromSeconds(5)))
                dir.Delete();
            PacketBufferPool.Trim();
        }
    }
}
