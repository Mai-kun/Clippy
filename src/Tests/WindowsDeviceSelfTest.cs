#if WINDOWS
using static Clippy.ConfigSelfTest;

namespace Clippy;

internal sealed partial class ScreenCapture
{
    // Exercise the same swap and shutdown as recovery, without opening a graphics adapter.
    internal static class WindowsDeviceSelfTest
    {
        private enum Fault { None, Device, Context, MissingContext, Wrapper, MissingWrapper, Staging, Retire }
        private sealed class InjectedFailure : Exception { }

        private sealed class Resource(List<Resource> released) : IDisposable
        {
            public bool FailOnRelease;

            public void Dispose()
            {
                released.Add(this);
                if (FailOnRelease) throw new InjectedFailure();
            }
        }

        public static void Run()
        {
            var released = new List<Resource>();
            Resource? device = null, context = null, wrapper = null;

            void Attempt(Fault fault)
            {
                released.Clear();
                var previous = (device, context, wrapper);
                var nextDevice = new Resource(released);
                var nextContext = new Resource(released);
                var nextWrapper = new Resource(released);

                void Open(out Resource d, out Resource c)
                {
                    if (fault == Fault.Device) throw new InjectedFailure();
                    d = nextDevice;
                    if (fault == Fault.Context) throw new InjectedFailure();
                    c = fault == Fault.MissingContext ? null! : nextContext;
                }

                Resource Wrap(Resource d)
                {
                    Expect(d, nextDevice, "wrapping the wrong device");
                    Expect((device, context, wrapper), previous, "published before wrapping");
                    if (fault == Fault.Wrapper) throw new InjectedFailure();
                    return fault == Fault.MissingWrapper ? null! : nextWrapper;
                }

                void ReleaseStaging()
                {
                    Expect((device, context, wrapper), previous, "published before releasing staging");
                    if (fault == Fault.Staging) throw new InjectedFailure();
                }

                if (fault == Fault.Retire) wrapper!.FailOnRelease = true;
                var failed = false;
                try
                {
                    ReplaceDevice(ref device, ref context, ref wrapper, Open, Wrap, ReleaseStaging);
                }
                catch (InjectedFailure) { failed = true; }
                catch (InvalidOperationException) when (fault is Fault.MissingContext or Fault.MissingWrapper)
                {
                    failed = true;
                }

                Expect(failed, fault != Fault.None, $"fault propagation at {fault}");
                // Once retirement starts the new set must remain installed even if Dispose fails.
                var committed = fault is Fault.None or Fault.Retire;
                Expect((device, context, wrapper), committed ? (nextDevice, nextContext, nextWrapper) : previous,
                    $"device set after {fault}");
                Resource[] expected = fault switch
                {
                    Fault.Device => [],
                    Fault.Context or Fault.MissingContext => [nextDevice],
                    Fault.Wrapper or Fault.MissingWrapper => [nextContext, nextDevice],
                    Fault.Staging => [nextWrapper, nextContext, nextDevice],
                    _ when previous.device is null => [],
                    _ => [previous.wrapper!, previous.context!, previous.device!],
                };
                Expect(released.SequenceEqual(expected), true, $"release order and ownership after {fault}");
            }

            Attempt(Fault.Wrapper); // Startup has no prior device set.
            Attempt(Fault.None);
            Attempt(Fault.Device);
            Attempt(Fault.Context);
            Attempt(Fault.MissingContext);
            Attempt(Fault.Wrapper);
            Attempt(Fault.MissingWrapper);
            Attempt(Fault.Staging);
            Attempt(Fault.None);
            Attempt(Fault.Retire);
            Attempt(Fault.None);
            Attempt(Fault.Wrapper);

            Resource[] remaining = [wrapper!, context!, device!];
            released.Clear();
            ReleaseDeviceSet(ref device, ref context, ref wrapper);
            ReleaseDeviceSet(ref device, ref context, ref wrapper);
            Expect(device is null && context is null && wrapper is null, true, "shutdown retained a device");
            Expect(released.SequenceEqual(remaining), true, "shutdown after failed recovery must release once");

            var closed = new List<nint>();
            Expect(NvencDirectVideoEncoder.Adopt(1, _ => null, closed.Add) is null, true, "missing headers");
            try
            {
                NvencDirectVideoEncoder.Adopt(2, _ => throw new InjectedFailure(), closed.Add);
                throw new InvalidOperationException("NVENC initialization failure lost");
            }
            catch (InjectedFailure) { }
            Expect(closed.SequenceEqual(new nint[] { 1, 2 }), true, "partial NVENC sessions released once");
        }
    }
}
#endif
