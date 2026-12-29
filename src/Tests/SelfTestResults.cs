namespace Clippy;

// A prerequisite can be missing inside a helper, after a check has already started.
// Report its outcome only here, when the check has finished unwinding.
internal sealed class SelfTestSkippedException(string reason) : Exception(reason) { }

internal sealed class SelfTestResults(TextWriter output, bool requireAll)
{
    private int passed, failed, skipped;

    internal SelfTestResults() : this(Console.Out, Environment.GetEnvironmentVariable("CLIPPY_REQUIRE_ALL_TESTS") == "1") { }

    internal void Check(string name, Action test) => Check(name, () =>
    {
        test();
        return null;
    });

    internal void Check(string name, Func<string?> test)
    {
        string? error;
        try
        {
            error = test();
        }
        catch (SelfTestSkippedException ex)
        {
            Skip(name, ex.Message);
            return;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        if (error is null)
        {
            passed++;
            output.WriteLine($"[ OK ] {name}");
        }
        else
        {
            failed++;
            output.WriteLine($"[FAIL] {name}: {error}");
        }
    }

    private void Skip(string name, string reason)
    {
        skipped++;
        output.WriteLine($"[SKIP] {name}: {reason}");
    }

    internal static int Unsupported(string suite, string reason)
    {
        var results = new SelfTestResults();
        results.Skip(suite, reason);
        return results.Finish(suite);
    }

    internal int Finish(string suite)
    {
        var status = failed != 0 ? "FAILED" : skipped != 0 ? "INCOMPLETE" : "OK";
        output.WriteLine($"{suite} SELFTEST: {status} (passed={passed}, failed={failed}, skipped={skipped})");
        return failed + (requireAll ? skipped : 0);
    }
}
