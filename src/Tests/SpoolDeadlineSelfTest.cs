namespace Clippy;

internal static class SpoolDeadlineSelfTest
{
    private static StoredPacket Packet(double time) => new(PacketBufferPool.Rent(1), 1, time, true);

    // Keep the first write outstanding until the flush is waiting. The next
    // write then stays in flight until the caller has received its answer.
    internal static string? Watermark()
    {
        var dir = Directory.CreateTempSubdirectory("clippy-fence-");
        using var first = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var later = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var writes = 0;
        try
        {
            using var spool = new DiskSpooler("video", () =>
            {
                var initial = ++writes == 1;
                (initial ? first : later).Set();
                (initial ? resume : finish).Wait(15000);
                return 190;
            }, dir.FullName);
            var result = DiskSpooler.FlushResult.Failed;
            var waiter = new Thread(() => result = spool.Flush(10000)) { IsBackground = true };
            spool.Evict(Packet(0));
            try
            {
                if (!first.Wait(5000)) return "writer did not start";
                waiter.Start();
                if (!SpinWait.SpinUntil(() => waiter.ThreadState.HasFlag(ThreadState.WaitSleepJoin), 5000))
                    return "flush did not wait for the first packet";
                for (int i = 1; i <= 100; i++)
                    spool.Evict(Packet(i));
                resume.Set();
                if (!later.Wait(5000) || !waiter.Join(3000))
                    return "later writes delayed the flush";
                return result == DiskSpooler.FlushResult.Complete && spool.Profile.Pending > 0
                    ? null : $"flush returned {result} with {spool.Profile.Pending} bytes outstanding";
            }
            finally
            {
                resume.Set();
                finish.Set();
                if (waiter.IsAlive) waiter.Join(5000);
            }
        }
        finally { dir.Delete(); }
    }

    internal static string? WriteTimeout() => Stall(read: false, reset: false);
    internal static string? ReadTimeout() => Stall(read: true, reset: false);
    internal static string? Reset() => Stall(read: true, reset: true);

    private static string? Stall(bool read, bool reset)
    {
        var dir = Directory.CreateTempSubdirectory("clippy-stall-");
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        void Hold()
        {
            blocked.Set();
            if (!release.Wait(15000)) release.Set();
        }

        var ring = new RingBuffer(1, isVideo: true);
        try
        {
            using var spool = new DiskSpooler("video", () => { if (!read) Hold(); return 190; }, dir.FullName);
            if (read) spool.BeforeReadForTest = Hold;
            ring.OnEvicted = spool.Evict;
            ring.Push([1], 0, true);
            ring.Push([2], 2, true);
            try
            {
                if (!read)
                {
                    if (!blocked.Wait(5000)) return "writer did not start";
                    return spool.Flush(100) == DiskSpooler.FlushResult.TimedOut && spool.Profile.Pending > 0
                        ? null : "timed out write was treated as complete";
                }

                if (spool.Flush() != DiskSpooler.FlushResult.Complete) return "could not stage the disk tail";
                var export = Task.Run(() =>
                {
                    var deadline = Environment.TickCount64 + (reset ? 10000 : 1000);
                    var packets = DiskSpooler.SliceHybrid(ring, spool, 0, 2, deadline, out var status);
                    return (packets, status);
                });
                if (!blocked.Wait(5000)) return "reader did not start";
                // Neither the ring nor Reset may wait behind the read.
                ring.Push([3], 4, true);
                if (reset) spool.Reset(4);
                if (!export.Wait(3000) || release.IsSet)
                    return "export, eviction or reset waited for the reader";
                var (packets, status) = export.Result;
                if (reset)
                {
                    // The retired request is still in the OS read. The new
                    // generation must wait for its own data, not fail as busy.
                    spool.Evict(Packet(5));
                    if (spool.Flush(100) != DiskSpooler.FlushResult.TimedOut)
                        return "retired read refused the next generation";
                }
                var expected = reset ? DiskSpooler.FlushResult.Failed : DiskSpooler.FlushResult.TimedOut;
                return status == expected && packets.Count == 1 && packets[0].Span[0] == 2
                    ? null : $"expected {expected} and the RAM snapshot, got {status} and {packets.Count} packets";
            }
            finally { release.Set(); }
        }
        finally
        {
            ring.Clear();
            dir.Delete();
        }
    }
}
