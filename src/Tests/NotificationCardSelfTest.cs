namespace Clippy;

/// <summary>
/// The notification card: where its parts go, how it fades and, on Windows, the pixels that are drawn.
/// Nothing is shown on the screen and no sound is played, so this can run next to a game.
/// </summary>
internal static class NotificationCardSelfTest
{
    private static readonly NotificationPayload Plain = new() { Title = "Clip Saved", Subtitle = "0:30 · 12.4 MB" };
    private static readonly NotificationPayload WithBar = Plain with { Progress = 0.5 };
    private static readonly NotificationPayload Sticky = Plain with { Sticky = true };

    public static int Run()
    {
        var failures = 0;
        failures += Check("Layout: the paddings are even with and without a bar, at every scale", Paddings);
        failures += Check("Layout: a long message wraps instead of widening the card", LongMessage);
        failures += Check("Layout: breaking a text loses and overflows nothing", Wrapping);
        failures += Check("Fade: in, hold, out, gone", FadeLifecycle);
        failures += Check("Fade: a new text in the middle of a fade ends up opaque", FadeInterrupted);
        failures += Check("Update card: says what is new, not how to install", UpdateSummary);
        failures += Check("Saved card: the length rounds to the nearest second", SavedCard);
        failures += Check("Recorder cards: a recorder that saves nothing says so in Sound Only mode too", RecorderCards);
        failures += Check("Sounds: a saved clip and a refused one have a whole one each", Sounds);
#if WINDOWS
        failures += Check("Windows: the toast and Sound Only show no card", OtherStyles);
        failures += Check("Windows: the card lands in the corner of the monitor it was given", Placement);
        failures += Check("Windows: border, paddings and bar as drawn", Pixels);
        failures += Check("Windows: every card is opaque, whatever was shown before it", Sequence);
#endif
        Console.WriteLine(failures == 0 ? "CARD SELFTEST: OK" : $"CARD SELFTEST: FAILED ({failures})");
        return failures;
    }

    private static int Check(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine($"[ OK ] {name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            return 1;
        }
    }

    private static void Expect<T>(T actual, T expected, string label)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
            throw new InvalidOperationException($"{label}: got {actual}, expected {expected}");
    }

    private static void ExpectAbout(int actual, int expected, int tolerance, string label)
    {
        if (Math.Abs(actual - expected) > tolerance)
            throw new InvalidOperationException($"{label}: got {actual}, expected {expected} +-{tolerance}");
    }

    /// <summary>
    /// The sounds are compiled into the program, and a mistake there ends in a save that is answered by
    /// silence.
    /// </summary>
    private static void Sounds()
    {
        var sounds = new List<byte[]>();
        foreach (var name in new[] { "DefaultSound.wav", "NotSavedSound.wav" })
        {
            using var stream = typeof(NotificationCardSelfTest).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"'{name}' is missing from this build (check Clippy.csproj)");
            var wav = new byte[stream.Length];
            stream.ReadExactly(wav);
            if (wav.AsSpan(Samples(wav)).IndexOfAnyExcept((byte)0) < 0)
                throw new InvalidOperationException($"there is no sound in '{name}'");
            sounds.Add(wav);
        }

        Expect(sounds[0].AsSpan().SequenceEqual(sounds[1]), false, "one sound for both answers");
    }

    /// <summary>Where the samples of a wav are. Throws when it is cut short or is not plain 16-bit PCM.</summary>
    internal static Range Samples(byte[] wav)
    {
        string Tag(int at) => System.Text.Encoding.ASCII.GetString(wav, at, 4);
        Expect(Tag(0) + Tag(8), "RIFFWAVE", "kind of file");
        Expect(BitConverter.ToInt32(wav, 4) + 8, wav.Length, "length the header promises");

        var data = 0..0;
        for (var at = 12; at + 8 <= wav.Length;)
        {
            var body = at + 8;
            var length = BitConverter.ToInt32(wav, at + 4);
            if (length < 0 || body + length > wav.Length)
                throw new InvalidOperationException($"the '{Tag(at)}' part of the sound is cut short");
            if (Tag(at) == "fmt ")
            {
                Expect(BitConverter.ToInt16(wav, body), (short)1, "format (1 is PCM)");
                Expect(BitConverter.ToInt16(wav, body + 14), (short)16, "bits per sample");
            }
            if (Tag(at) == "data")
                data = body..(body + length);
            at = body + length + (length & 1);
        }

        return data;
    }

    /// <summary>A made-up font whose letters are all equally wide.</summary>
    private static CardLayout Layout(NotificationPayload payload, float scale = 1f) =>
        CardLayout.Compute(payload, scale, text => (int)(text.Length * 8 * scale), text => (int)(text.Length * 6 * scale));

    private static void Paddings()
    {
        foreach (var scale in new[] { 1f, 1.25f, 1.5f, 2f })
        {
            int Px(int design) => (int)MathF.Round(design * scale);
            var plain = Layout(Plain, scale);
            Expect(plain.Width, Px(CardLayout.DesignWidth), $"width at {scale}");
            Expect(plain.Border, Px(1), $"border at {scale}");

            // Above the capitals of the title and below the last baseline.
            var above = plain.Title.Baseline - Px(10);
            ExpectAbout(plain.Height - plain.Message[^1].Baseline, above, 1, $"air below the text at {scale}");

            var barred = Layout(WithBar, scale);
            var bar = barred.Bar ?? throw new InvalidOperationException("no bar");
            Expect(barred.Title.Baseline, plain.Title.Baseline, $"title with a bar at {scale}");
            Expect(barred.Width - bar.Right, bar.Left, $"sides of the bar at {scale}");
            ExpectAbout(barred.Height - bar.Bottom, bar.Left, 1, $"air below the bar at {scale}");
            if (bar.Top - barred.Message[^1].Baseline < Px(12))
                throw new InvalidOperationException($"the bar touches the text at {scale}");
        }

        var single = Layout(Plain with { Subtitle = "" });
        Expect(single.Message.Count, 0, "lines of an empty message");
        ExpectAbout(single.Height - single.Title.Baseline, single.Title.Baseline - 10, 1, "air below a title alone");
    }

    private static void LongMessage()
    {
        var plain = Layout(Plain);
        var two = Layout(Plain with { Subtitle = "v1.9.0 is available. Right-click the tray icon and choose Check for Updates." });
        Expect(two.Width, plain.Width, "width with a long message");
        Expect(two.Message.Count, 2, "lines");
        if (two.Height <= plain.Height || two.Height - two.Message[^1].Baseline != plain.Height - plain.Message[^1].Baseline)
            throw new InvalidOperationException("the card did not grow with its text");

        var endless = Layout(Plain with { Title = new string('W', 200), Subtitle = string.Join(' ', Enumerable.Repeat("word", 200)) });
        Expect(endless.Message.Count, CardLayout.MaxMessageLines, "lines of an endless message");
        foreach (var text in new[] { endless.Title.Text, endless.Message[^1].Text })
        {
            if (!text.EndsWith('\u2026'))
                throw new InvalidOperationException($"'{text}' was cut without an ellipsis");
        }
    }

    private static void Wrapping()
    {
        static int Width(string text) => text.Length;

        const string text = "A disk error at C:\\Users\\somebody\\AppData\\Local\\Clippy ended\r\n the\trecording \U0001F600\U0001F600\U0001F600.";
        for (var width = 3; width < 90; width++)
        {
            var lines = CardLayout.Wrap(text, width, 1000, Width);
            if (lines.Find(line => line.Length > width) is { } wide)
                throw new InvalidOperationException($"'{wide}' is wider than {width}");
            Expect(string.Concat(string.Concat(lines).Where(c => c != ' ')),
                string.Concat(text.Where(c => !char.IsWhiteSpace(c))), $"the text broken at {width}");
            if (lines.Exists(line => char.IsLowSurrogate(line[0])))
                throw new InvalidOperationException($"an emoji was split at {width}");
        }

        Expect(CardLayout.Wrap(" \r\n ", 10, 3, Width).Count, 0, "lines of blank text");
        // A letter wider than the card still has to end.
        Expect(CardLayout.Wrap("ab", 0, 5, Width).Count, 2, "lines when nothing fits");
    }

    private static void FadeLifecycle()
    {
        var fade = new CardFade();
        Expect(fade.IsOver(0), true, "over before the first card");
        Expect(fade.Alpha(0), 0, "opacity before the first card");

        const long shown = 5000;
        fade.Show(Plain, shown);
        Expect(fade.IsOver(shown), false, "over at the start");
        Expect(fade.Alpha(shown), 0, "opacity at the start");
        var hold = shown + CardFade.FadeInMs;
        Expect(fade.Alpha(hold), 255, "opacity after the fade-in");
        Expect(fade.Alpha(hold + Plain.HoldMs), 255, "opacity at the end of the hold");
        ExpectAbout(fade.Alpha(hold + Plain.HoldMs + CardFade.FadeOutMs / 2), 127, 2, "opacity in the fade-out");
        Expect(fade.IsOver(hold + Plain.HoldMs + CardFade.FadeOutMs), true, "over after the fade-out");

        fade.Show(Sticky, shown);
        Expect(fade.Alpha(hold + 10 * Plain.HoldMs), 255, "opacity of a sticky card");
        Expect(fade.IsOver(hold + CardFade.StickyMs + CardFade.FadeOutMs), true, "a sticky card nobody replaced is over");
    }

    private static void FadeInterrupted()
    {
        var fadeOut = CardFade.FadeInMs + Plain.HoldMs;
        foreach (var at in new[] { 0, 10, 60, 119, 120, 1000, fadeOut + 1, fadeOut + 110, fadeOut + 219 })
        {
            foreach (var next in new[] { Plain, Sticky })
            {
                var fade = new CardFade();
                fade.Show(Plain, 0);
                var before = fade.Alpha(at);
                fade.Show(next, at);
                ExpectAbout(fade.Alpha(at), before, 3, $"opacity right after a new text at {at} ms");
                Expect(fade.Alpha(at + CardFade.FadeInMs), 255, $"opacity soon after a new text at {at} ms");
                Expect(fade.Alpha(at + next.HoldMs), 255, $"opacity later after a new text at {at} ms");
            }
        }
    }

    private static void UpdateSummary()
    {
        const string installation = """
            ### Installation Options
            - **Installer (`Clippy-Setup.exe`):** Recommended. Installs Clippy with shortcuts.

            Hotkeys: **F8** — 30 seconds, **F9** — 3 minutes.


            """;
        const string link = "**Full Changelog**: https://github.com/Mai-kun/Clippy/compare/v1.8.0...v1.8.1";
        const string generated = installation + """
            ## What's Changed
            * fix(nvenc): clips of 1 GB instead of 20 MB by @somebody in https://github.com/Mai-kun/Clippy/pull/4


            """ + link;
        Expect(UpdateService.ExtractChangeSummary(generated), "Clips of 1 GB instead of 20 MB", "generated notes");
        Expect(UpdateService.ExtractChangeSummary(generated.ReplaceLineEndings("\r\n")), "Clips of 1 GB instead of 20 MB", "notes with CRLF");
        Expect(UpdateService.ExtractChangeSummary("# 1.8.0\n\nUnified cards: the same on Windows and Linux.\n"),
            "Unified cards: the same on Windows and Linux.", "notes written by hand");
        Expect(UpdateService.ExtractChangeSummary(installation + link), "", "a release without a pull request");
        Expect(UpdateService.ExtractChangeSummary("Smaller clips.\n\n" + installation + link), "Smaller clips.", "notes above the installation options");
        Expect(UpdateService.ExtractChangeSummary("## What's Changed\n\n**Full Changelog**: https://x"), "", "notes without a change");
    }

    /// <summary>
    /// A clip the encoder closes at 29.96 s is a 30 s clip to the player. Truncating instead of
    /// rounding printed "0:29", which reads as a recorder that came up a second short -- the exact
    /// complaint this rounding was introduced for. AwayFromZero, so 179.96 s is 3:00 and not 2:59.
    /// </summary>
    private static void SavedCard()
    {
        var presenter = new LastCard();
        NotificationCenter.SetPresenter(presenter);
        try
        {
            foreach (var (seconds, stamp) in new[]
                     {
                         (29.96, "0:30"), (179.96, "3:00"), (0.4, "0:00"), (0.5, "0:01"), (2.5, "0:03"),
                         (30, "0:30"), (180, "3:00"), (9, "0:09"), (60, "1:00"),
                     })
            {
                NotificationCenter.ClipSaved(seconds, 12.4);
                var text = presenter.Payload.Subtitle;
                Expect((text.Split(" · ")[0], text.EndsWith("4 MB", StringComparison.Ordinal)), (stamp, true), $"card of a clip of {seconds} s, '{text}'");
            }

            NotificationCenter.ClipSaved(30, 12.4, soundIsDown: true);
            Expect(presenter.Payload.Subtitle.EndsWith("4 MB · no sound", StringComparison.Ordinal), true, "the card says that there is no sound");
            NotificationCenter.ClipSaved(8, 1, requestedSeconds: 30);
            Expect(presenter.Payload.Subtitle.Split(" · ")[0], "0:08 of 0:30", "short replay");
            NotificationCenter.ClipSaved(29.96, 1, requestedSeconds: 30);
            Expect(presenter.Payload.Subtitle.Split(" · ")[0], "0:30", "full replay");
        }
        finally
        {
            NotificationCenter.SetPresenter(null);
        }
    }

    private static void RecorderCards()
    {
        var presenter = new LastCard();
        NotificationCenter.SetPresenter(presenter);
        try
        {
            NotificationCenter.RecordingPaused(true);
            Expect((presenter.Payload.Title, presenter.Payload.ForceVisual), ("Recording Paused", true), "pause");
            NotificationCenter.RecordingPaused(false);
            Expect(presenter.Payload.Subtitle, "Building new replay history.", "resume");
            NotificationCenter.RecorderNotice("Not Recording", "no encoder", notRecording: true);
            Expect((presenter.Payload.Subtitle, presenter.Payload.ForceVisual), ("no encoder", true), "card without an encoder");
            NotificationCenter.RecorderNotice("Recording Without NVENC", "old driver", notRecording: false);
            Expect((presenter.Payload.Subtitle, presenter.Payload.ForceVisual), ("old driver", false), "card of a fallback");
            NotificationCenter.ClipNotSaved("no encoder");
            Expect((presenter.Payload.Subtitle, presenter.Payload.ForceVisual), ("no encoder", true), "card of a refused clip");

            var warned = false;
            NotificationCenter.ReportHistory(true, ref warned);
            Expect((presenter.Payload.Title, presenter.Payload.ForceVisual), ("Reduced Replay History", false), "disk failure");
            NotificationCenter.ClipNotSaved("disk full");
            NotificationCenter.ReportHistory(true, ref warned);
            Expect(presenter.Payload.Title, "Clip Not Saved", "a repeated disk warning replaced the export error");
            NotificationCenter.ReportHistory(false, ref warned);
            Expect(presenter.Payload.Title, "Clip Not Saved", "history refill overwrote a failure");
            NotificationCenter.ReportHistory(true, ref warned);
            Expect(presenter.Payload.Title, "Reduced Replay History", "new disk failure after refill");
            presenter.Unavailable = true;
            NotificationCenter.RecorderNotice("Recording Resumed", "Capture is working.", false);
        }
        finally
        {
            NotificationCenter.SetPresenter(null);
        }
    }

    private sealed class LastCard : INotificationPresenter
    {
        public NotificationPayload Payload { get; private set; } = new();
        public bool Unavailable;
        public void ShowOrUpdate(NotificationPayload payload)
        {
            if (Unavailable) throw new IOException("notification surface disconnected");
            Payload = payload;
        }
        public void Dispose() { }
    }

#if WINDOWS
    private const uint CardColor = 0x1E1E1E, BorderColor = 0x3D3D3D, TrackColor = 0x3D3D3D, AccentColor = 0x22C55E;

    /// <summary>The overlay style is left out, as this would show it on the screen.</summary>
    private static void OtherStyles()
    {
        var config = new ClippyConfig();
        var toasts = new List<string>();
        using var presenter = new WindowsNotificationPresenter(() => config, (title, text) => toasts.Add($"{title}: {text}"));
        config.NotificationType = "windows_toast";
        presenter.ShowOrUpdate(Plain);
        presenter.ShowOrUpdate(Plain with { Title = "Clip Not Saved", ForceVisual = true });
        Expect(string.Join(" / ", toasts), $"Clip Saved: {Plain.Subtitle} / Clip Not Saved: {Plain.Subtitle}", "toasts");

        config.NotificationType = "none";
        presenter.ShowOrUpdate(Plain);
        Expect(toasts.Count, 2, "toasts after a clip in Sound Only mode");
    }

    /// <summary>
    /// The second monitor of a desk starts at x=1920 or wherever the user put it. Subtracting from the
    /// primary screen's width would put the card on the wrong one.
    /// </summary>
    private static void Placement()
    {
        var (x, y) = OverlayNotification.CornerInWorkArea(workRight: 3840, workTop: 30, width: 320, margin: 16);
        Expect(x, 3840 - 16 - 320, "left edge on the second monitor");
        Expect(y, 30 + 16, "top edge on the second monitor");
    }

    /// <summary>
    /// What GDI made of the layout: a brush of the wrong colour or a text off its padding shows up only here.
    /// </summary>
    private static void Pixels()
    {
        foreach (var dpi in new[] { 96u, 120u, 144u, 192u })
        {
            using var overlay = new OverlayNotification();
            var (plain, pixels) = overlay.RenderForTest(dpi, Plain);
            uint At(int x, int y) => BitConverter.ToUInt32(pixels, (y * plain.Width + x) * 4) & 0xFFFFFF;

            // The hairline is there on all four sides and is exactly as thick as asked.
            var (midX, midY) = (plain.Width / 2, plain.Height / 2);
            for (var i = 0; i <= plain.Border; i++)
            {
                var expected = i < plain.Border ? BorderColor : CardColor;
                Expect(At(midX, i), expected, $"top edge, pixel {i} at {dpi} DPI");
                Expect(At(midX, plain.Height - 1 - i), expected, $"bottom edge, pixel {i} at {dpi} DPI");
                Expect(At(i, midY), expected, $"left edge, pixel {i} at {dpi} DPI");
                Expect(At(plain.Width - 1 - i, midY), expected, $"right edge, pixel {i} at {dpi} DPI");
            }

            // The ink of a text without descenders or round letters at its ends, measured inside the frame.
            var text = new NotificationPayload { Title = "HIH", Subtitle = "HIH" };
            (plain, pixels) = overlay.RenderForTest(dpi, text);
            int left = plain.Width, top = plain.Height, bottom = 0;
            for (var y = plain.Border; y < plain.Height - plain.Border; y++)
            {
                for (var x = plain.Border; x < plain.Width - plain.Border; x++)
                {
                    if (At(x, y) is CardColor || y < plain.CornerRadius && (x < plain.CornerRadius || x >= plain.Width - plain.CornerRadius)
                        || y >= plain.Height - plain.CornerRadius && (x < plain.CornerRadius || x >= plain.Width - plain.CornerRadius))
                        continue;
                    (left, top, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(bottom, y));
                }
            }

            var tolerance = (int)MathF.Ceiling(dpi / 96f) + 1;
            ExpectAbout(left, plain.TextX, tolerance, $"left edge of the text at {dpi} DPI");
            ExpectAbout(plain.Height - 1 - bottom, top, tolerance, $"air above and below the text at {dpi} DPI");

            (plain, pixels) = overlay.RenderForTest(dpi, WithBar);
            var bar = plain.Bar!.Value;
            var barY = (bar.Top + bar.Bottom) / 2;
            Expect(At(bar.Left + (bar.Right - bar.Left) / 4, barY), AccentColor, $"filled half of the bar at {dpi} DPI");
            Expect(At(bar.Left + (bar.Right - bar.Left) * 3 / 4, barY), TrackColor, $"empty half of the bar at {dpi} DPI");
            Expect(At(midX, bar.Bottom + 2), CardColor, $"below the bar at {dpi} DPI");
        }
    }

    /// <summary>
    /// One window and one bitmap serve every card, and cards differ in size. A card has to come out the
    /// same as on a fresh window whatever was shown before it, opaque everywhere but in the corners, and
    /// the resizing in between must not leave GDI objects behind: a process has 10,000 of them, and this
    /// one runs for days.
    /// </summary>
    private static void Sequence()
    {
        var tall = new NotificationPayload { Title = "Clippy Update", Subtitle = string.Join(' ', Enumerable.Repeat("words", 40)) };
        using var overlay = new OverlayNotification();
        var (layout, expected) = overlay.RenderForTest(96, Plain);
        var r = layout.CornerRadius;
        for (var y = 0; y < layout.Height; y++)
        {
            for (var x = 0; x < layout.Width; x++)
            {
                var inCorner = (x < r || x >= layout.Width - r) && (y < r || y >= layout.Height - r);
                if (!inCorner)
                    Expect(expected[(y * layout.Width + x) * 4 + 3], (byte)255, $"opacity at ({x},{y})");
            }
        }
        Expect(expected[3], (byte)0, "opacity of the outermost corner pixel");

        foreach (var (label, before) in new[] { ("a tall card", tall), ("a card with a bar", WithBar) })
        {
            var (_, actual) = overlay.RenderForTest(96, before, Plain);
            if (!actual.AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException($"a plain card after {label} is drawn differently");
        }

        var process = System.Diagnostics.Process.GetCurrentProcess().Handle;
        var gdiBefore = GetGuiResources(process, 0);
        for (var i = 0; i < 25; i++)
            overlay.RenderForTest(i % 2 == 0 ? 96u : 144u, Plain, tall, WithBar, Plain);
        var leaked = GetGuiResources(process, 0) - gdiBefore;
        if (leaked > 10)
            throw new InvalidOperationException($"100 cards left {leaked} GDI objects behind");
    }

    /// <summary>GR_GDIOBJECTS is 0.</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetGuiResources(nint process, int flags);
#endif
}
