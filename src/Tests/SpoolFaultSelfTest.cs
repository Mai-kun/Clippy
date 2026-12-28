namespace Clippy;

internal static class SpoolFaultSelfTest
{
    // A regular file where OpenFile expects a directory fails on both platforms,
    // even when a test runs with permission to write anywhere.
    internal static string? UnavailableDirectory()
    {
        var root = Directory.CreateTempSubdirectory("clippy-spool-fault-");
        var path = Path.Combine(root.FullName, "spool");
        var logs = LogPaths.LogsDirectory;
        try
        {
            LogPaths.LogsDirectory = root.FullName;
            File.WriteAllText(path, "keep");
            using var spool = new DiskSpooler("video", 190, path);
            void Evict(byte second)
            {
                var data = PacketBufferPool.Rent(1);
                data[0] = second;
                spool.Evict(new StoredPacket(data, 1, second, true));
            }

            foreach (byte second in new byte[] { 0, 31 })
            {
                Evict(second);
                if (!SpinWait.SpinUntil(() => spool.Profile.Pending == 0, 5000) ||
                    !spool.Degraded || spool.Flush() != DiskSpooler.FlushResult.Failed)
                    return $"failed segment creation at {second} s reported as a successful write";
            }
            if (File.ReadAllText(path) != "keep" || File.ReadAllLines(Path.Combine(root.FullName, "update.log")).Length != 1)
                return "the blocking file was modified or the same failure was logged repeatedly";

            File.Delete(path);
            Evict(60);
            if (spool.Flush() != DiskSpooler.FlushResult.Failed || Directory.Exists(path))
                return "disk retry ignored the cooldown after a second failed open";

            Evict(62);
            Evict(63);
            if (spool.Flush() != DiskSpooler.FlushResult.Complete || spool.Degraded)
                return "segment creation did not recover";
            var tail = spool.ReadRange(0, 63);
            return tail.Count == 2 && tail[0].Span[0] == 62 && tail[1].Span[0] == 63
                ? null : "history crossed the failed segment boundary";
        }
        finally
        {
            LogPaths.LogsDirectory = logs;
            root.Delete(recursive: true);
        }
    }
}
