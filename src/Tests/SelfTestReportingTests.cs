namespace Clippy;

internal static class SelfTestReportingTests
{
    public static void Run()
    {
        static void Missing() => throw new SelfTestSkippedException("missing tool");
        static string? NoDisplay() => throw new SelfTestSkippedException("no display");
        static void Broken() => throw new InvalidOperationException("failure");

        Verify(requireAll: true, success: true, r =>
        {
            r.Check("one", () => { });
            r.Check("two", () => null);
        }, "[ OK ] one", "[ OK ] two", "TEST SELFTEST: OK (passed=2, failed=0, skipped=0)");

        Verify(requireAll: false, success: false, r => r.Check("bad", () => "broken"),
            "[FAIL] bad: broken", "TEST SELFTEST: FAILED (passed=0, failed=1, skipped=0)");

        foreach (var strict in new[] { false, true })
        {
            Verify(strict, success: !strict, r => r.Check("probe", Missing),
                "[SKIP] probe: missing tool", "TEST SELFTEST: INCOMPLETE (passed=0, failed=0, skipped=1)");
        }

        Verify(requireAll: false, success: true, r =>
        {
            r.Check("probe", Missing);
            r.Check("tray", NoDisplay);
        }, "[SKIP] probe: missing tool", "[SKIP] tray: no display",
            "TEST SELFTEST: INCOMPLETE (passed=0, failed=0, skipped=2)");

        Verify(requireAll: false, success: false, r =>
        {
            r.Check("probe", Missing);
            r.Check("boom", Broken);
            r.Check("last", () => null);
        }, "[SKIP] probe: missing tool", "[FAIL] boom: InvalidOperationException: failure",
            "[ OK ] last", "TEST SELFTEST: FAILED (passed=1, failed=1, skipped=1)");
    }

    // Keep simulated failures and skips out of the parent suite's output.
    private static void Verify(bool requireAll, bool success, Action<SelfTestResults> exercise, params string[] expected)
    {
        using var output = new StringWriter();
        var results = new SelfTestResults(output, requireAll);
        exercise(results);
        var exit = results.Finish("TEST");
        ConfigSelfTest.Expect(exit == 0, success, "self-test exit status");
        ConfigSelfTest.Expect(output.ToString(), string.Join(output.NewLine, expected) + output.NewLine, "self-test report");
    }
}
