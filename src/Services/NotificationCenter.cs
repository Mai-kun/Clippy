namespace Clippy;

/// <summary>
/// One notification pipeline for both platforms.
///
/// Every announcement the program makes -- a saved clip, an update check, the progress of a
/// download -- is built HERE as a <see cref="NotificationPayload"/> and handed to whichever
/// <see cref="INotificationPresenter"/> the running platform installed. Windows and Linux stopped
/// drifting the moment the texts, the timings and the routing rules stopped living in two files.
///
/// The presenter decides WHERE a payload lands (the game overlay card, the system toast, or
/// nowhere); this class decides WHAT is said and never touches a window itself, so a headless run
/// (--self-update from a terminal) degrades to silence without a null check at every call site.
/// </summary>
internal static class NotificationCenter
{
    /// <summary>Installed by the platform's run path; null (a no-op) until then.</summary>
    private static INotificationPresenter? presenter;

    /// <summary>
    /// Installs the platform's presenter. Called once per recorder run; a second call replaces the
    /// first (a restart inside one process life, which only the tests do).
    /// </summary>
    public static void SetPresenter(INotificationPresenter? value) => presenter = value;

    private static void Dispatch(NotificationPayload payload) => presenter?.ShowOrUpdate(payload);

    // --- The shared accent for the progress bar, the one colour both cards draw themselves ---
    // The green the Linux card's check badge used to carry; with the badge gone the accent lives
    // in the progress fill, where it reads as "this is moving" on both platforms alike.
    internal const byte AccentR = 34, AccentG = 197, AccentB = 94;          // #22C55E
    internal const byte TrackR = 61, TrackG = 61, TrackB = 61;              // #3D3D3D

    // --- The announcements, in the words both platforms share ---

    /// <summary>
    /// The clip card. The SOUND is not part of this: it is platform-native (winmm on Windows,
    /// pw-play on Linux) and stays at the export site, which already knows the config. The text is
    /// what the player wants -- length and disk cost -- not a path.
    /// </summary>
    /// <param name="soundIsDown">Sound is wanted and cannot be recorded, which nobody would hear before the next clip.</param>
    public static void ClipSaved(double clipSeconds, double megabytes, bool soundIsDown = false, double requestedSeconds = 0)
    {
        // Rounded, not truncated: a 30 s clip that the encoder closed at 29.96 s is 30 s to the
        // player, and "0:29" reads as a clip that came up a second short -- i.e. as a recorder
        // bug, not as a GOP boundary. AwayFromZero so .5 always goes up.
        var total = (int)Math.Round(clipSeconds, MidpointRounding.AwayFromZero);
        var requested = (int)Math.Round(requestedSeconds, MidpointRounding.AwayFromZero);
        var duration = total < requested ? $"{ClipStamp(total)} of {ClipStamp(requested)}" : ClipStamp(total);
        Dispatch(new NotificationPayload
        {
            Kind = NotificationKind.ClipSaved,
            Title = "Clip Saved",
            Subtitle = $"{duration} · {megabytes:F1} MB{(soundIsDown ? " · no sound" : "")}",
        });
    }

    /// <summary>
    /// The recorder does something else than the settings ask for, or nothing at all. In that case no key
    /// will save a clip, and it is shown in Sound Only mode as well.
    /// </summary>
    public static void RecorderNotice(string title, string reason, bool notRecording)
    {
        try
        {
            Dispatch(new NotificationPayload
            {
                Kind = NotificationKind.Info,
                Title = title,
                Subtitle = reason,
                ForceVisual = notRecording,
                HoldMs = 4500,
            });
        }
        catch (Exception) { } // A failed presenter must not end the recorder's health check.
    }

    internal static void RecordingPaused(bool paused) =>
        RecorderNotice(paused ? "Recording Paused" : "Resuming Recording",
            paused ? "Replay history cleared." : "Building new replay history.", notRecording: true);

    // Called by the tray health checks, never by an encoder. A first successful
    // write ends the I/O failure, but the missing history still needs to refill.
    internal static bool ReducedHistory(DiskSpooler? video, DiskSpooler? audio, double requestedFrom) =>
        video is not null && audio is not null &&
        (video.Degraded || audio.Degraded || Math.Max(video.LostUntil, audio.LostUntil) >= requestedFrom);

    internal static void ReportHistory(bool reduced, ref bool warned)
    {
        if (reduced == warned) return;
        warned = reduced;
        if (reduced)
            RecorderNotice("Reduced Replay History", "Hybrid disk buffer unavailable or refilling. Clips may be shorter.", false);
    }

    /// <summary>Called once per recording, after releasing the replay lock.</summary>
    public static void ReplayLimited()
    {
        const string message = "Replay memory limit reached. Clips may be shorter. Choose Hybrid for more history.";
        Console.WriteLine(message);
        // A slow desktop notification must not block an encoder or PipeWire callback.
        _ = Task.Run(() => Reply(message, holdMs: 6500));
    }

    /// <summary>
    /// A hotkey that saved nothing. Shown even in Sound Only mode: a sound cannot give the reason, and it
    /// can be turned off. The player would find out hours later that the moment is gone.
    /// </summary>
    public static void ClipNotSaved(string reason) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Clip Not Saved",
        Subtitle = reason,
        ForceVisual = true,
    });

    /// <summary>Shown in every mode: a key that does nothing would only be noticed when a clip is missing.</summary>
    public static void HotkeysOff() => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Hotkeys Are Off",
        Subtitle = "Windows refused them. Save clips from the tray menu.",
        ForceVisual = true,
    });

    /// <summary>m:ss -- 6:05, not 365 s; zero-padded seconds so widths stay stable.</summary>
    internal static string ClipStamp(int totalSeconds) => $"{totalSeconds / 60}:{totalSeconds % 60:D2}";

    public static void CheckingForUpdates() => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Checking,
        Title = "Checking for Updates",
        Subtitle = "Contacting GitHub...",
        Sticky = true,
        ForceVisual = true,
    });

    public static void UpToDate(string currentVersion) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.UpToDate,
        Title = "Up to Date",
        Subtitle = $"Clippy {currentVersion} is the latest version",
        ForceVisual = true,
    });

    /// <summary>
    /// One download step. Called once per buffer chunk; a 90 ms throttle keeps the card (or the
    /// toast) from repainting per 64 KB, and the final 100% never needs to squeeze through -- the
    /// Installing step that always follows draws the full bar itself.
    /// </summary>
    public static void UpdateDownloading(string version, long bytesRead, long? totalBytes)
    {
        var now = Environment.TickCount64;
        if (now - lastProgressTicks < 90)
            return;
        lastProgressTicks = now;

        var mbRead = bytesRead / 1048576.0;
        if (totalBytes is var total && total > 0)
        {
            // Determinate: the card grows its bar, the fill tracks the real fraction.
            var progress = Math.Clamp(bytesRead / (double)total, 0, 1);
            Dispatch(new NotificationPayload
            {
                Kind = NotificationKind.UpdateProgress,
                Title = $"Downloading {version}...",
                Subtitle = $"{mbRead:F1} / {total / 1048576.0:F1} MB · {(int)Math.Round(progress * 100)}%",
                Progress = progress,
                Sticky = true,
                ForceVisual = true,
            });
        }
        else
        {
            // The server sent no length (chunked): the bar is shown but sweeps, because an
            // honest unknown beats a lying percentage.
            Dispatch(new NotificationPayload
            {
                Kind = NotificationKind.UpdateProgress,
                Title = $"Downloading {version}...",
                Subtitle = $"{mbRead:F1} MB downloaded...",
                Indeterminate = true,
                Sticky = true,
                ForceVisual = true,
            });
        }
    }

    private static long lastProgressTicks;

    public static void UpdateInstalling(string version, string stageDetail) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.UpdateProgress,
        Title = $"Installing {version}...",
        Subtitle = stageDetail,
        Progress = 1.0,
        Sticky = true,
        ForceVisual = true,
    });

    /// <summary>
    /// The one card a human is meant to READ, not just glimpse: the hold is stretched past the
    /// usual 2.6 s because the summary under the title is the only report of what changed.
    /// </summary>
    public static void UpdateCompleted(string version, string changeSummary) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.UpdateSuccess,
        Title = $"Updated to {version}",
        Subtitle = changeSummary,
        ForceVisual = true,
        HoldMs = 4500,
    });

    public static void UpdateFailed(string error) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.UpdateError,
        Title = "Update Failed",
        Subtitle = error,
        ForceVisual = true,
    });

    /// <summary>
    /// The --updated announcement, from the one-shot marker the apply wrote before restarting: the
    /// release's own summary line, or, when it has none, what the apply did. The marker is deleted on
    /// read, so a later plain restart does not re-announce an old update; with no marker (an update from
    /// a build older than the marker's introduction, or a wiped logs dir) the card still shows the
    /// version, just with the generic text.
    ///
    /// The builds without a marker, up to v1.7.0, have an updater that replaces only Clippy.exe in a
    /// portable copy. Its clippy_nvenc.dll is still the one it was first unpacked with, and nothing else
    /// will ever say so.
    /// </summary>
    public static void UpdateCompletedFromMarker(string fallbackVersion)
    {
        if (UpdateService.ReadUpdateSummaryMarker() is { } marker)
        {
            // Builds up to 1.9.0 wrote the first line of the release notes as it was, which is a list of
            // downloads in raw Markdown. A summary made by this build has no Markdown left in it.
            var hasSummary = marker.ReleaseNotes.Length > 0 && !marker.ReleaseNotes.Contains("**");
            UpdateCompleted(marker.Version, hasSummary ? marker.ReleaseNotes : marker.WhatChanged);
        }
        else if (OperatingSystem.IsWindows() && !UpdateService.IsInstalled)
        {
            UpdateCompleted(fallbackVersion,
                "The old updater replaced only Clippy.exe. Please unpack the whole zip over this folder once.");
        }
        else
        {
            UpdateCompleted(fallbackVersion, "Recording continues as before.");
        }
    }

    /// <summary>
    /// Clippy.exe is new and the DLL next to it is not. Recording may go on, but with faults that were
    /// fixed long ago, and only the user can put it right.
    /// </summary>
    public static void UpdateIncomplete() => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Update Not Complete",
        Subtitle = "clippy_nvenc.dll is old. Please unpack the whole zip over this folder once.",
        ForceVisual = true,
    });

    /// <summary>Not forced: nobody asked, and the tray menu goes on offering it.</summary>
    public static void UpdateAvailable(string version) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Clippy Update",
        Subtitle = $"{version} is available. Choose Update to {version} in the tray menu.",
        HoldMs = 4500,
    });

    /// <summary>
    /// The answer to something the user just did. Shown in Sound Only mode as well, where a click that
    /// has no visible effect would look like a broken menu.
    /// </summary>
    public static void Reply(string text, int holdMs = 4500) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Clippy",
        Subtitle = text,
        ForceVisual = true,
        HoldMs = holdMs,
    });

    /// <summary>The live preview the tray menu fires when a notification mode is picked.</summary>
    public static void NotificationModePreview(string label) => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Notifications",
        Subtitle = label,
        ForceVisual = true,
    });

    public static void AlreadyRunning() => Dispatch(new NotificationPayload
    {
        Kind = NotificationKind.Info,
        Title = "Clippy",
        Subtitle = "Clippy is already running in the system tray.",
        ForceVisual = true,
    });
}

/// <summary>What kind of thing is being announced; the presenter may style by it.</summary>
internal enum NotificationKind
{
    ClipSaved,
    Checking,
    UpToDate,
    UpdateProgress,
    UpdateSuccess,
    UpdateError,
    Info,
}

/// <summary>
/// One notification, fully described. Everything the card needs to draw itself, and everything
/// the presenter needs to route it, travels together -- so a card already on screen can be
/// re-drawn in place from a newer payload with no flicker and no fade restart.
/// </summary>
internal sealed record NotificationPayload
{
    public NotificationKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";

    /// <summary>
    /// 0.0..1.0 for a determinate fill; null means "no bar". <see cref="Indeterminate"/> is the
    /// third state: a bar is drawn, but it sweeps instead of filling (the server sent no length).
    /// </summary>
    public double? Progress { get; init; }

    public bool Indeterminate { get; init; }

    /// <summary>
    /// True while an operation is in flight (checking, downloading, installing): the card does not
    /// start its close timer and lives until a non-sticky payload replaces it.
    /// </summary>
    public bool Sticky { get; init; }

    /// <summary>Show visually even in Sound Only mode (a manual update check must be seen).</summary>
    public bool ForceVisual { get; init; }

    /// <summary>How long the card holds before fading out; the completed card stretches this.</summary>
    public int HoldMs { get; init; } = 2600;
}

/// <summary>
/// The platform's notification surface: the game overlay card where it can come up, the system
/// toast where it cannot. <see cref="ShowOrUpdate"/> is the contract that makes live progress
/// possible: an update to a card already on screen replaces its content in place, and only the
/// payload decides whether the close timer runs. Dispose tears the surfaces down with the run
/// that installed the presenter.
/// </summary>
internal interface INotificationPresenter : IDisposable
{
    void ShowOrUpdate(NotificationPayload payload);
}
