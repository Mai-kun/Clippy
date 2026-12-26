#if WINDOWS
using System.Diagnostics;

namespace Clippy;

internal sealed partial class ScreenCapture
{
    // Trace identifiers. Only the repeat timer may abandon acquisition on contention.
    private enum SyncOperation
    {
        Wgc = 1, Repeat = 2, Health = 3, RecoverClose = 4, RecoverOpen = 5, Audio = 6, Shutdown = 7
    }

    private readonly ref struct CaptureSync
    {
        private readonly object? gate;
        private readonly SyncOperation operation;
        private readonly long requested, acquired;

        internal bool Entered => gate is not null;

        internal CaptureSync(object sync, SyncOperation operation)
        {
            this.operation = operation;
            bool trace = CaptureTrace.Enabled;
            requested = trace ? Stopwatch.GetTimestamp() : 0;
            if (operation == SyncOperation.Repeat)
            {
                if (!Monitor.TryEnter(sync))
                {
                    if (trace) CaptureTrace.Write((int)operation, requested, Stopwatch.GetTimestamp(), 0);
                    return;
                }
            }
            else
            {
                Monitor.Enter(sync);
            }
            acquired = trace ? Stopwatch.GetTimestamp() : 0;
            gate = sync;
        }

        public void Dispose()
        {
            if (gate is null)
                return;

            long released = acquired != 0 ? Stopwatch.GetTimestamp() : 0;
            Monitor.Exit(gate);
            if (acquired != 0)
                CaptureTrace.Write((int)operation, requested, released, acquired);
        }
    }
}
#endif
