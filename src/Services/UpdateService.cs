using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Clippy;

/// <summary>The result of asking GitHub what the newest published release is.</summary>
internal readonly record struct UpdateInfo(bool Available, string Tag, string DownloadUrl, string ReleaseNotes)
{
    public static UpdateInfo UpToDate => new(false, "", "", "");

    /// <summary>Why the check has no answer, for the user; null when it has one.</summary>
    public string? Problem { get; init; }

    public static UpdateInfo Unknown(string problem) => UpToDate with { Problem = problem };
}

/// <summary>
/// Checks GitHub Releases for a newer build and installs it in place.
///
/// ponytail: JsonDocument, not a deserialised type. Native AOT has no reflection-based JSON, and the
/// one field pair we need does not justify hand-writing a serialisation context for a response that
/// is somebody else's to change.
///
/// The version is a constant rather than the assembly version because a self-updating single file has
/// no way to learn its own release: the binary on disk is whatever the last update wrote, and its PE
/// metadata is not a reliable record of which tag produced it. Bumping it is a deliberate one-line
/// act at release time.
/// </summary>
internal static class UpdateService
{
    public const string CurrentVersion = "v1.20.0";
    private const string ApiUrl = "https://api.github.com/repos/Mai-kun/Clippy/releases/latest";

    /// <summary>Installer, used when the running copy was installed by the setup.</summary>
    private const string AssetSetup = "Clippy-Setup.exe";

    /// <summary>
    /// Zip, used by a copy the user just unpacked somewhere. The name is load-bearing: every release
    /// before v1.0.4 ships this exact asset, and renaming it would leave those builds looking for
    /// something no release contains, quietly ending updates for everyone already on v1.0.3.
    /// </summary>
    private const string AssetPortable = "Clippy-win-x64.zip";

    /// <summary>
    /// Tarball of the Linux build. Releases ship it alongside the Windows assets, and it must stay
    /// invisible to the asset picker on Windows: a tarball cannot be applied by either apply path
    /// below, and the exact-name match is what keeps a Windows copy from ever choosing it.
    /// </summary>
    private const string AssetLinux = "Clippy-linux-x64.tar.gz";

    /// <summary>
    /// Inno Setup drops unins000.exe in the application folder, so its presence is what tells the two
    /// installation shapes apart. There is no other reliable marker: a portable folder and an
    /// installed one contain the same Clippy.exe.
    /// </summary>
    public static bool IsInstalled =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>The only asset that can update THIS copy: how it is applied follows from what it is.</summary>
    internal static string WantedAsset => !OperatingSystem.IsWindows() ? AssetLinux
        : IsInstalled ? AssetSetup : AssetPortable;

    public static string Version => CurrentVersion;

    /// <summary>
    /// Held by whoever is writing a clip, for as long as that takes. An update ends the process with
    /// Environment.Exit, which stops the other threads wherever they are, so it takes this first and
    /// keeps it: the clip in progress is finished and no new one is begun. A recorder that was told to
    /// stop does the same before it takes the capture and the history down.
    /// </summary>
    internal static readonly SemaphoreSlim ExportSlot = new(1, 1);

    /// <summary>A long clip is written in seconds; an export that takes this long is not going to finish.</summary>
    internal static readonly TimeSpan ExportWait = TimeSpan.FromSeconds(60);

    internal static bool ReserveFinalExport(TimeSpan timeout)
    {
        if (ExportSlot.Wait(timeout))
            return true;

        Console.WriteLine("Shutdown: another clip is still being written. Skipping the final export.");
        return false;
    }

    /// <summary>
    /// How long a download may go without a single byte. There is deliberately no limit on the whole:
    /// a slow line that keeps moving gets there in the end.
    /// </summary>
    private static readonly TimeSpan DownloadStall = TimeSpan.FromSeconds(60);

    private static int applying;
    private static bool exportsHeld;

    private static string SummaryMarkerPath => Path.Combine(LogPaths.LogsDirectory, "update-summary.txt");

    /// <summary>
    /// Asks GitHub for the latest release. Every failure -- no network, DNS, rate limit, a changed
    /// response shape -- is absorbed and reported as "no update", because a recorder that refuses to
    /// start because a check failed is worse than one that quietly stays on its version.
    /// </summary>
    public static Task<UpdateInfo> CheckForUpdateAsync(CancellationToken cancellationToken = default) =>
        CheckForUpdateAsync(ApiUrl, cancellationToken);

    internal static async Task<UpdateInfo> CheckForUpdateAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

            // GitHub answers 403 Forbidden to any request without a User-Agent. This one line is the
            // difference between the check working and always failing.
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Clippy-App");

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log($"GitHub API returned {(int)response.StatusCode} {response.ReasonPhrase}; staying on {CurrentVersion}.");
                return UpdateInfo.Unknown($"GitHub answered {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? "" : "";
            // The body is the release notes: the one human-readable line the completed card shows
            // after the restart. First non-empty, non-marker line, capped -- the card is a report,
            // not a changelog.
            var releaseNotes = "";
            if (root.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind == JsonValueKind.String)
                releaseNotes = ExtractChangeSummary(bodyElement.GetString() ?? "");

            if (!IsNewer(tag, CurrentVersion))
            {
                Log($"The latest release '{tag}' is not newer than {CurrentVersion}; staying on {CurrentVersion}.");
                return UpdateInfo.UpToDate;
            }

            var wanted = WantedAsset;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array ||
                FindAsset(assets, wanted) is not { } downloadUrl)
            {
                // There is something newer, so "up to date" would be the wrong answer.
                Log($"Release {tag} has no '{wanted}'; staying on {CurrentVersion}.");
                return UpdateInfo.Unknown($"Release {tag} has no {wanted} yet");
            }

            Log($"Update available: {CurrentVersion} -> {tag} ({downloadUrl}).");
            return new UpdateInfo(true, tag, downloadUrl, releaseNotes);
        }
        catch (Exception ex)
        {
            Log($"Update check failed ({ex.GetType().Name}: {ex.Message}):{Environment.NewLine}{ex}");
            return UpdateInfo.Unknown(ex is JsonException ? "GitHub sent an unexpected answer" : "GitHub could not be reached");
        }
    }

    /// <summary>
    /// The newer version a check has found, for the row in the tray menu; null when none is known. A check
    /// that fails later says nothing about it and does not take it back.
    /// </summary>
    public static string? AvailableTag => availableTag;

    private static volatile string? availableTag;

    /// <summary>
    /// One check, and what follows from it. False when GitHub gave no answer.
    ///
    /// Asking from the menu means "update me", so that installs what it finds, which replaces the program
    /// and ends the process. The check at startup only mentions it: replacing a program under a user who
    /// did not ask for it, mid-game, is not a decision software should make on its own.
    /// </summary>
    public static async Task<bool> CheckAndReportAsync(bool userInitiated)
    {
        // Only for somebody who waits for it: this card stays until another one replaces it.
        if (userInitiated)
            NotificationCenter.CheckingForUpdates();

        var info = await CheckForUpdateAsync().ConfigureAwait(false);
        Report(info, userInitiated);
        if (userInitiated && info.Available)
            await ApplyUpdateAsync(info.Tag, info.DownloadUrl, info.ReleaseNotes).ConfigureAwait(false);
        return info.Problem is null;
    }

    /// <summary>
    /// The check at startup. Started at logon, Clippy is often running before the network is, so it is
    /// repeated until there is an answer.
    /// </summary>
    public static async Task CheckInBackgroundAsync()
    {
        while (!await CheckAndReportAsync(userInitiated: false).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromHours(1)).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps the result for the menu and tells the user, who hears about a failure or about nothing new
    /// only after asking, and about a new version once.
    /// </summary>
    internal static void Report(UpdateInfo info, bool userInitiated)
    {
        if (info.Problem is { } problem)
        {
            if (userInitiated)
                NotificationCenter.UpdateFailed(problem);
            return;
        }

        var known = availableTag;
        availableTag = info.Available ? info.Tag : null;
        if (!info.Available && userInitiated)
            NotificationCenter.UpToDate(Version);
        else if (info.Available && !userInitiated && info.Tag != known)
            NotificationCenter.UpdateAvailable(info.Tag);
    }

    /// <summary>
    /// The download address of an asset, or null. The checksum GitHub reports for it becomes the fragment
    /// of the address, a part that is never sent to a server, so that <see cref="DownloadReleaseAsync"/>
    /// can compare it with what arrived.
    /// </summary>
    private static string? FindAsset(JsonElement assets, string wanted)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var name) || !asset.TryGetProperty("browser_download_url", out var url) ||
                !string.Equals(name.GetString(), wanted, StringComparison.OrdinalIgnoreCase))
                continue;

            // Null for files uploaded before GitHub began to report it.
            var digest = asset.TryGetProperty("digest", out var element) ? element.GetString() : null;
            return digest?.StartsWith("sha256:", StringComparison.Ordinal) == true
                ? $"{url.GetString()}{ChecksumFragment}{digest["sha256:".Length..]}"
                : url.GetString();
        }

        return null;
    }

    private const string ChecksumFragment = "#sha256=";

    /// <summary>
    /// Compares two tags as dotted numbers. Anything unparseable counts as "not newer", so a
    /// malformed tag can never make the app offer itself as an update to itself.
    /// </summary>
    private static bool IsNewer(string candidate, string current)
    {
        static int[] Parts(string v) => v.TrimStart('v').Split('.')
            .Select(p => int.TryParse(p, out var n) ? n : 0)
            .ToArray();

        var a = Parts(candidate);
        var b = Parts(current);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
                return x > y;
        }

        return false;
    }

    /// <summary>
    /// The one line of the release notes the completed card shows: the first change GitHub lists under
    /// "What's Changed", or the first line of text when there is no such list, because no pull request was
    /// merged. The release workflow puts the same "Installation Options" into every release, and they say
    /// nothing about what is new. Markdown, the author and the link are stripped.
    /// </summary>
    internal static string ExtractChangeSummary(string body)
    {
        var lines = body.Split('\n').Select(line => line.Trim()).ToArray();
        int Heading(string text) => Array.FindIndex(lines, line => line.StartsWith('#') && line.Contains(text));
        var notes = Heading("What's Changed") is >= 0 and var changes ? lines.Skip(changes + 1)
            : Heading("Installation Options") is >= 0 and var installation ? lines.Take(installation)
            : lines;
        foreach (var raw in notes)
        {
            if (raw.StartsWith('#') || raw.StartsWith('!') || raw.StartsWith('<') || raw.StartsWith("**Full Changelog"))
                continue;
            var line = raw.TrimStart('*', '-', '+', ' ').Replace("**", "").Replace("`", "").Trim();
            // "* fix(tray): the menu opens by @user in https://github.com/..."
            var author = line.LastIndexOf(" by @", StringComparison.Ordinal);
            if (author > 0)
                line = line[..author];
            var prefix = line.IndexOf(": ", StringComparison.Ordinal);
            if (prefix > 0 && line[..prefix].All(c => char.IsAsciiLetterLower(c) || "()-/!".Contains(c)))
                line = line[(prefix + 2)..];
            if (line.Length == 0)
                continue;
            line = char.ToUpperInvariant(line[0]) + line[1..];
            return line.Length <= 120 ? line : line[..117] + "...";
        }
        return "";
    }

    /// <summary>
    /// Downloads the release, unpacks it, and installs it in place -- via the setup installer, a
    /// detached copy script, or (on Linux) an in-place swap of everything the release ships plus
    /// restart. Progress goes to the NotificationCenter, so both platforms' cards show a live bar.
    ///
    /// On Windows a running image cannot overwrite its own exe, so the copy happens from a process
    /// that outlives this one: apply_update.cmd for the portable shape, the silent Inno Setup run
    /// for the installed one. Linux allows swapping a running binary (rename the old file away --
    /// the running process keeps its inode -- and move the new one in), so the tarball path does
    /// the whole job itself and restarts via exec.
    ///
    /// What is applied and what is left alone is a per-path contract below: the release's own
    /// payload (on Linux that includes libclippy_linux.so, whose ABI the binary is compiled
    /// against) goes in, the user's data (config.json, clips, logs) never does. Before the
    /// restart, a one-shot summary marker lands next to the logs; the --updated startup reads it
    /// to announce what changed, since the restart itself cannot speak for the new process.
    /// </summary>
    public static async Task ApplyUpdateAsync(string version, string downloadUrl, string releaseNotes = "")
    {
        // The menu stays usable during a download; a second click must not start a second installer.
        if (Interlocked.Exchange(ref applying, 1) != 0)
        {
            Log("An update is already being installed.");
            return;
        }

        try
        {
            Log($"Starting update installation from: {downloadUrl}");
            if (!OperatingSystem.IsWindows())
            {
                await ApplyViaTarballAsync(version, downloadUrl, releaseNotes).ConfigureAwait(false);
            }
            else if (IsInstalled)
            {
                await ApplyViaSetupAsync(version, downloadUrl, releaseNotes).ConfigureAwait(false);
            }
            else
            {
                await ApplyViaZipAsync(version, downloadUrl, releaseNotes).ConfigureAwait(false);
            }

            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log($"Update installation failed ({ex.GetType().Name}: {ex.Message}):{Environment.NewLine}{ex}");
            // This process goes on recording: exports have to work again, and nothing may claim later
            // that the update went in.
            RemoveIfPresent(SummaryMarkerPath);
            if (exportsHeld)
            {
                exportsHeld = false;
                ExportSlot.Release();
            }

            Interlocked.Exchange(ref applying, 0);
            NotificationCenter.UpdateFailed("The current version still works.");
        }
    }

    /// <summary>Waits for a clip that is being written and keeps the next one from starting.</summary>
    private static async Task HoldExportsAsync()
    {
        exportsHeld = await ExportSlot.WaitAsync(ExportWait).ConfigureAwait(false);
        if (!exportsHeld)
            Log($"A clip is still being written after {ExportWait.TotalSeconds:F0} s; updating anyway.");
    }

    /// <summary>
    /// The one-shot marker the restart cannot carry in its arguments: WHAT changed in the system
    /// (which files the apply touched) plus the release's own one-line summary. Written next to
    /// the logs before the restart; the --updated startup reads and deletes it.
    /// </summary>
    private static void WriteUpdateSummaryMarker(string version, string releaseNotes, string whatChanged)
    {
        try
        {
            var logDir = LogPaths.LogsDirectory;
            Directory.CreateDirectory(logDir);
            var lines = new List<string> { version, whatChanged };
            if (releaseNotes.Length > 0)
                lines.Add(releaseNotes);
            File.WriteAllLines(SummaryMarkerPath, lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not write the update summary marker ({ex.GetType().Name}); the restart will show a generic report.");
        }
    }

    /// <summary>
    /// The --updated counterpart: reads and DELETES the marker (one shot -- a later plain restart
    /// must not re-announce an old update), or reports null so the caller shows the generic text.
    /// </summary>
    public static (string Version, string WhatChanged, string ReleaseNotes)? ReadUpdateSummaryMarker()
    {
        try
        {
            var path = SummaryMarkerPath;
            if (!File.Exists(path))
                return null;
            var lines = File.ReadAllLines(path);
            File.Delete(path);
            if (lines.Length == 0)
                return null;
            return (lines[0],
                lines.Length > 1 ? lines[1] : "",
                lines.Length > 2 ? string.Join(" ", lines.Skip(2)) : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// One download for all three apply paths. A server that closes the connection early still
    /// hands back a file -- no exception, just fewer bytes -- so the announced Content-Length,
    /// when there is one, is checked against what landed on disk: a truncated archive must die
    /// here, before anything of it touches the working install. The stream is copied in 64 KB
    /// chunks with the running total reported to the NotificationCenter (which throttles the
    /// card to ~11 updates a second), so the bar moves while the bytes land.
    ///
    /// HttpClient.Timeout ends with the headers when the body is streamed, so a server that stops
    /// halfway would be waited for forever. The clock here is restarted by every chunk instead.
    ///
    /// A checksum in the fragment of the address is compared as well. It comes from the same place as the
    /// file, so it proves that the file arrived as it was published, not who published it.
    ///
    /// file:// is not a scheme the release server hands out; it exists for --test-update-apply,
    /// which exercises the apply logic against a local archive without a GitHub release.
    /// </summary>
    internal static async Task DownloadReleaseAsync(
        string version, string url, string targetPath, string what, TimeSpan? stallTimeout = null)
    {
        var stall = stallTimeout ?? DownloadStall;
        Log($"Downloading {what} to: {targetPath}");

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            File.Copy(uri.LocalPath, targetPath, overwrite: true);
        }
        else
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Clippy-App");
            using var stalled = new CancellationTokenSource(stall);
            try
            {
                using var response = await client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stalled.Token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(stalled.Token).ConfigureAwait(false);
                await using (var target = File.Create(targetPath))
                {
                    var buffer = new byte[64 * 1024];
                    long bytesRead = 0;
                    int chunk;
                    while (true)
                    {
                        stalled.CancelAfter(stall);
                        chunk = await source.ReadAsync(buffer, stalled.Token).ConfigureAwait(false);
                        if (chunk == 0)
                            break;
                        await target.WriteAsync(buffer.AsMemory(0, chunk)).ConfigureAwait(false);
                        bytesRead += chunk;
                        NotificationCenter.UpdateDownloading(version, bytesRead, total);
                    }
                }

                if (total is { } expected)
                {
                    var actual = new FileInfo(targetPath).Length;
                    if (actual != expected)
                        throw new IOException(
                            $"{what}: download incomplete ({actual} of {expected} bytes); nothing is applied.");
                }
            }
            catch (OperationCanceledException) when (stalled.IsCancellationRequested)
            {
                throw new IOException($"{what}: the server sent nothing for {stall.TotalSeconds:F0} s; nothing is applied.");
            }
        }

        if (uri?.Fragment.StartsWith(ChecksumFragment, StringComparison.Ordinal) == true)
        {
            await using var file = File.OpenRead(targetPath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(file).ConfigureAwait(false));
            if (!actual.Equals(uri.Fragment[ChecksumFragment.Length..], StringComparison.OrdinalIgnoreCase))
                throw new IOException($"{what}: the checksum differs from the published one ({actual}); nothing is applied.");
        }

        Log($"Downloaded {what} successfully ({new FileInfo(targetPath).Length} bytes).");
    }

    /// <summary>
    /// The Linux apply path: download the tarball, unpack it into a temp directory, and replace
    /// EVERYTHING the release ships in place. The release carries more than the main binary:
    /// libclippy_linux.so is the in-process capture/encode bridge whose ABI the binary is
    /// compiled against -- swapping only the binary left a new Clippy on an old .so, which is the
    /// "updated and now capture is dead" mix; config.example.json, install.sh and uninstall.sh
    /// carry the same version's settings shape and install steps. The user's data (config.json
    /// with its hotkeys and encoder, clips/, logs/, portal_token.txt) is never in a release
    /// archive and is skipped even if a hand-built one contains it.
    ///
    /// Each file is renamed away before its replacement lands: a .so the running process has
    /// mapped refuses O_WRONLY (ETXTBSY), so the copy-over can only work as move-then-copy (the
    /// running image keeps its inode). Renames are journaled so a failed copy rolls the whole set
    /// back rather than leaving a half-replaced install.
    ///
    /// The restart goes through exec when it can: the process image is replaced in place, the PID
    /// survives, and the systemd unit that started this run never sees its main process exit --
    /// a start-then-exit restart would have the unit deactivate and (KillMode=control-group, the
    /// default) kill the successor that was just born into its cgroup. The single-instance lock
    /// is released first either way, and the restart carries --updated (the new run announces the
    /// new version, as the Windows paths already do) and --restart-handoff (it waits for the
    /// lock instead of exiting as a duplicate).
    /// </summary>
    private static async Task ApplyViaTarballAsync(string version, string downloadUrl, string releaseNotes)
    {
        // A new folder that only this user can enter: /tmp is shared, and a fixed name there belongs to
        // whichever account updated first.
        var work = Directory.CreateTempSubdirectory("clippy-update-").FullName;
        var tarPath = Path.Combine(work, "release.tar.gz");
        var extractDir = Path.Combine(work, "files");

        try
        {
            await DownloadReleaseAsync(version, downloadUrl, tarPath, "tarball").ConfigureAwait(false);
            NotificationCenter.UpdateInstalling(version, "Extracting & updating app + native bridge...");

            Directory.CreateDirectory(extractDir);
            // System.Formats.Tar's strict parser chokes on the GNU-flavoured headers the release
            // CI writes ("Unable to parse number"), so extraction goes through the same tar binary
            // that produced the archive -- and that install.sh requires anyway.
            var tarStart = new ProcessStartInfo("tar") { RedirectStandardError = true };
            foreach (var argument in new[] { "-xzf", tarPath, "-C", extractDir })
                tarStart.ArgumentList.Add(argument);
            using var tar = Process.Start(tarStart);
            if (tar is null)
                throw new InvalidOperationException("tar could not be started; the archive cannot be unpacked");
            var tarErrors = tar.StandardError.ReadToEndAsync();
            if (!tar.WaitForExit(120_000) || tar.ExitCode != 0)
                throw new InvalidOperationException(
                    $"tar extraction failed (exit {tar.ExitCode}): {tarErrors.Result.Trim()}");

            var currentBinary = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentBinary) || !File.Exists(currentBinary))
                throw new InvalidOperationException("the running binary's path is unknown; it cannot be replaced");
            var installDir = Path.GetDirectoryName(currentBinary)!;

            // What the update may never touch, wherever it came from. install.sh is an
            // archive-root tool as well: install.sh itself never copies it into the app dir, and
            // running it from the app dir would re-install the app onto itself.
            static bool IsUserDataOrTool(string relative)
            {
                var fileName = Path.GetFileName(relative);
                return fileName.Equals("config.json", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("portal_token.txt", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("install.sh", StringComparison.OrdinalIgnoreCase)
                    || relative.StartsWith("clips", StringComparison.OrdinalIgnoreCase)
                    || relative.StartsWith("logs", StringComparison.OrdinalIgnoreCase);
            }

            var shipped = Directory
                .EnumerateFiles(extractDir, "*", SearchOption.AllDirectories)
                .Where(f => !IsUserDataOrTool(Path.GetRelativePath(extractDir, f)))
                .ToList();
            if (!shipped.Any(f => Path.GetFileName(f).Equals("Clippy", StringComparison.Ordinal)))
                throw new InvalidOperationException("no Clippy binary inside the downloaded archive");
            Log($"Applying {shipped.Count} file(s) from the archive into {installDir}.");

            var backups = new List<(string Destination, string Backup)>();
            try
            {
                foreach (var file in shipped)
                {
                    var destination = Path.Combine(installDir, Path.GetRelativePath(extractDir, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    var backup = destination + ".updatebak";
                    if (File.Exists(destination))
                        File.Move(destination, backup, overwrite: true);
                    backups.Add((destination, backup));

                    File.Copy(file, destination, overwrite: true);
                    // The tar extraction preserves the exec bit; File.Copy's mode handling is not
                    // part of any contract, so each file carries its extracted mode over.
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
                }

                VerifyStarts(currentBinary);
            }
            catch (Exception)
            {
                // Restore in reverse order: a failed update must not leave a broken install, so
                // every file the pass touched goes back to its backup (files the tarball did not
                // carry at all are untouched -- they never had a backup to restore).
                for (var i = backups.Count - 1; i >= 0; i--)
                {
                    var (destination, backup) = backups[i];
                    try
                    {
                        if (File.Exists(backup))
                            File.Move(backup, destination, overwrite: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log($"Could not restore {destination} from its backup ({ex.GetType().Name}).");
                    }
                }
                throw;
            }
            foreach (var (_, backup) in backups)
                RemoveIfPresent(backup);
            // Not left to the end: an exec that works never comes back here.
            RemoveFolder(work);

            await HoldExportsAsync().ConfigureAwait(false);

#if LINUX
            // Before the replacement starts, which would otherwise wait for a lock that this process
            // still holds and leave as a duplicate.
            LinuxSingleInstance.Release();
#endif

            // The restart is about to replace this process: the one report of what changed travels
            // in a file, and the --updated startup turns it into the completed card.
            WriteUpdateSummaryMarker(version, releaseNotes, "Your settings are kept.");

            NotificationCenter.UpdateInstalling(version, "Restarting into the new version...");
            var replayArguments = BuildRestartArguments();
            Log($"Update installed; restarting into {currentBinary} ({string.Join(' ', replayArguments)}).");

#if LINUX
            // exec first: the successor is THIS process, same PID, same unit -- on success the
            // call never returns. TryExecSelf's true means exec FAILED and this image is still
            // standing: fall through to start-then-exit, which under systemd trades the update
            // for a stopped unit but keeps the recording alive -- the rare path, not the plan.
            if (!LinuxProcess.TryExecSelf(currentBinary, replayArguments))
                return;
#endif
            var startInfo = new ProcessStartInfo(currentBinary) { UseShellExecute = false };
            foreach (var argument in replayArguments)
                startInfo.ArgumentList.Add(argument);
            Process.Start(startInfo);
        }
        catch (Exception)
        {
            RemoveFolder(work);
            throw;
        }
    }

    /// <summary>
    /// Runs a program once with --help and throws unless it answers. A binary that needs a newer glibc
    /// than this system has is replaced and exec'd without an error, and dies before its first line: by
    /// then the version that worked is gone. --help is answered before the instance lock is touched, so
    /// the recorder that is running does not notice.
    /// </summary>
    internal static void VerifyStarts(string binary)
    {
        using var process = Process.Start(new ProcessStartInfo(binary, "--help")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException($"{binary} could not be started");
        _ = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            process.Kill();
            throw new InvalidOperationException("the new version did not answer --help within 20 s");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"the new version does not run on this system (exit {process.ExitCode}): {errors.Result.Trim()}");
    }

    /// <summary>
    /// The arguments the update restart replays: whatever launched this run, plus the two
    /// handoff flags. The --test-update-apply hook is the exception: its restart carries the flag
    /// WITHOUT its URL argument, which the new image answers with a verification report and a
    /// clean exit -- replaying the URL would re-apply the same archive forever.
    /// </summary>
    private static string[] BuildRestartArguments()
    {
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToList();
        if (arguments.Contains("--test-update-apply", StringComparer.OrdinalIgnoreCase))
            return ["--test-update-apply", "--updated", "--restart-handoff"];

        arguments.Add("--updated");
        arguments.Add("--restart-handoff");
        return [.. arguments];
    }

    /// <summary>
    /// Downloads the installer and hands the update to it, silently.
    ///
    /// /VERYSILENT /SUPPRESSMSGBOXES /FORCECLOSEAPPLICATIONS /NORESTART is the headless update
    /// invocation, and it is started through a cmd that gives this process a moment to exit first and
    /// stays around to start Clippy again. The caller then exits, and the installer takes over.
    /// </summary>
    private static async Task ApplyViaSetupAsync(string version, string downloadUrl, string releaseNotes)
    {
        // Unique setup filename to prevent file locking/sharing violation conflicts with existing files in %TEMP%.
        var setupPath = Path.Combine(Path.GetTempPath(), $"Clippy-Setup-{Guid.NewGuid():N}.exe");

        try
        {
            await DownloadReleaseAsync(version, downloadUrl, setupPath, "installer").ConfigureAwait(false);

            // The file is about to be executed silently, with nobody watching: a plausible size
            // carrying garbage (a proxy error page, an HTML login wall) must be caught before
            // cmd runs it, not after a broken installer replaced the working install.
            VerifyExecutableImage(setupPath);
            NotificationCenter.UpdateInstalling(version, "Running silent installer...");
            await HoldExportsAsync().ConfigureAwait(false);
            WriteUpdateSummaryMarker(version, releaseNotes, "Your settings and shortcuts are kept.");

            try
            {
                Log($"Launching installer: {setupPath}");
                StartInstaller(setupPath, AppContext.BaseDirectory);
            }
            catch (Exception ex)
            {
                // Antivirus or the OS blocked the headless launch. The installer is already on disk,
                // so rather than reporting failure, open it as the ordinary visible Inno Setup wizard:
                // the user finishes the update by hand and nothing is lost. Environment.Exit so the
                // wizard is not fighting a running copy of Clippy.exe for the files it must replace.
                Log($"Silent launch failed ({ex.GetType().Name}: {ex.Message}); opening interactive installer.");
                // The wizard starts Clippy without --updated, so the marker would wait for a later
                // update and be read as that one's.
                RemoveIfPresent(SummaryMarkerPath);
                NotificationCenter.UpdateInstalling(version, "Silent launch failed; opening the installer window...");
                Process.Start(new ProcessStartInfo
                {
                    FileName = setupPath,
                    UseShellExecute = true // Opens the standard Inno Setup wizard with a window
                });
                Environment.Exit(0);
            }
        }
        catch (Exception)
        {
            RemoveIfPresent(setupPath);
            throw;
        }
    }

    private static async Task ApplyViaZipAsync(string version, string downloadUrl, string releaseNotes)
    {
        var temp = Path.GetTempPath();
        var zipPath = Path.Combine(temp, $"clippy_update_{Guid.NewGuid():N}.zip");
        var extractDir = Path.Combine(temp, "clippy_extracted");

        try
        {
            await DownloadReleaseAsync(version, downloadUrl, zipPath, "zip archive").ConfigureAwait(false);
            NotificationCenter.UpdateInstalling(version, "Extracting & updating app + native bridge...");

            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, true);

            Log($"Extracting archive to: {extractDir}");
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            // The archive must carry an exe, but the APPLY is not exe-only: the release zip
            // ships clippy_nvenc.dll (the native NVENC bridge a new exe is compiled against --
            // an updated exe left on the old DLL is the ABI mix that kills the encoder) and
            // config.example.json. Every file the archive brings is applied; the apply script
            // excludes the user's config.json, which a release never contains.
            var newExe = Directory
                .EnumerateFiles(extractDir, "Clippy.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (newExe is null)
                throw new InvalidOperationException("no Clippy.exe inside the downloaded archive");

            await HoldExportsAsync().ConfigureAwait(false);
            WriteUpdateSummaryMarker(version, releaseNotes, "Your settings and shortcuts are kept.");

            Log($"Launching detached apply script for: {extractDir}");
            StartPortableApply(extractDir, AppContext.BaseDirectory, zipPath);
        }
        catch (Exception)
        {
            RemoveIfPresent(zipPath);
            throw;
        }
    }

    private static void RemoveIfPresent(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not remove temporary file {path} ({ex.GetType().Name}).");
        }
    }

    private static void RemoveFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not remove temporary folder {path} ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// A PE image check for a file that is about to be executed unattended: the first two bytes
    /// of every Windows executable are "MZ", and anything else (an error page, an HTML document,
    /// an empty body from a captive portal) must not be handed to cmd as an installer.
    /// </summary>
    private static void VerifyExecutableImage(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[2];
        stream.ReadExactly(header);
        if (header[0] != (byte)'M' || header[1] != (byte)'Z')
            throw new IOException("the downloaded installer is not a Windows executable; nothing is applied");
    }

    private static void Log(string message) => LogDiagnostic($"Update: {message}");

    /// <summary>
    /// Writes a diagnostic (update checks, the audio encoder refusing to start, and friends) into
    /// logs/update.log. The console is hidden by the tray, and a fallback that "still works" is
    /// exactly how a machine ends up recording video with no sound and no file anywhere that says
    /// why. clippy-error.log is kept for real failures, so it is not copied there.
    /// </summary>
    public static void LogDiagnostic(string message)
    {
        try
        {
            var logDir = LogPaths.LogsDirectory;
            Directory.CreateDirectory(logDir);
            LogPaths.AppendCapped(
                Path.Combine(logDir, "update.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    /// <summary>
    /// The detached half of a portable update. Its paths arrive in environment variables (see
    /// <see cref="StartDetached"/>), so the text is the same, and pure ASCII, on every machine.
    ///
    /// robocopy, not copy: the release carries every file that ships (the exe, clippy_nvenc.dll,
    /// the sample config), the copy must survive the old exe still being locked when this script
    /// starts -- Clippy.exe exits only AFTER launching it -- and robocopy's exit codes tell a
    /// successful run (0-7) from a failed one (8+), which a bare `copy` cannot. The retry loop (20 s
    /// at least) outlives the old process's exit by a wide margin.
    ///
    /// Clippy has exited by the time any of this can fail, so every way out ends in starting it, with
    /// --restart-handoff in case the old process is slow to go. A copy
    /// that gave up may have replaced one of the exe and the DLL and not the other, and that pair does
    /// not work together, so both are put back first.
    /// </summary>
    internal const string ApplyScript = """
        @echo off
        setlocal EnableExtensions DisableDelayedExpansion
        set "SYS=%SystemRoot%\System32"
        set "QUIET=/nfl /ndl /njh /njs /np"
        set "REASON=the current version could not be backed up"
        "%SYS%\robocopy.exe" "%CLIPPY_APP%" "%CLIPPY_BACKUP%" Clippy.exe *.dll /r:2 /w:1 %QUIET% >nul
        if errorlevel 8 goto failed
        set /a tries=0
        :retry
        "%SYS%\ping.exe" -n 2 127.0.0.1 >nul
        rem A release never carries the user's own files, and a hand-built archive must not smuggle them in.
        "%SYS%\robocopy.exe" "%CLIPPY_FROM%" "%CLIPPY_APP%" /e /xf config.json apply_update.cmd /xd clips logs /r:0 /w:0 %QUIET% >nul
        if not errorlevel 8 goto copied
        set /a tries+=1
        if %tries% lss 20 goto retry
        set "REASON=the files could not be replaced"
        "%SYS%\robocopy.exe" "%CLIPPY_BACKUP%" "%CLIPPY_APP%" /r:2 /w:1 %QUIET% >nul
        :failed
        >>"%CLIPPY_LOG%" echo Update: %REASON%; starting the previous version again.
        del /q "%CLIPPY_MARKER%" 2>nul
        start "" "%CLIPPY_EXE%" --restart-handoff
        goto cleanup
        :copied
        start "" "%CLIPPY_EXE%" --updated
        :cleanup
        del /q "%CLIPPY_PACKAGE%" 2>nul
        rd /s /q "%CLIPPY_BACKUP%" 2>nul
        rem One line: this deletes the script, and cmd reads a script line by line.
        rd /s /q "%CLIPPY_FROM%" 2>nul & exit /b 0
        """;

    /// <summary>
    /// The installed counterpart, short enough to need no file. A command line given to cmd /c waits for
    /// a windowed program as a script does, so the installer's exit code decides what follows: a failed
    /// one must neither claim to be the new version nor leave the user without a recorder.
    /// </summary>
    private const string InstallCommand =
        "\"%SystemRoot%\\System32\\ping.exe\" -n 2 127.0.0.1 >nul" +
        " & (\"%CLIPPY_PACKAGE%\" /VERYSILENT /SUPPRESSMSGBOXES /FORCECLOSEAPPLICATIONS /NORESTART" +
        " && (start \"\" \"%CLIPPY_EXE%\" --updated)" +
        " || (del /q \"%CLIPPY_MARKER%\"" +
        " & (>>\"%CLIPPY_LOG%\" echo Update: the installer failed; starting the previous version again.)" +
        " & if exist \"%CLIPPY_EXE%\" start \"\" \"%CLIPPY_EXE%\" --restart-handoff))" +
        " & del /q \"%CLIPPY_PACKAGE%\"";

    internal static Process StartPortableApply(string extractDir, string appDir, string zipPath, string script = ApplyScript)
    {
        var backupDir = Path.TrimEndingDirectorySeparator(extractDir) + "_previous";
        // What an interrupted update left there must not be put back as if it were the current version.
        if (Directory.Exists(backupDir))
            Directory.Delete(backupDir, recursive: true);

        File.WriteAllText(Path.Combine(extractDir, "apply_update.cmd"), script.ReplaceLineEndings("\r\n"));
        return StartDetached("\"%CLIPPY_FROM%\\apply_update.cmd\"", appDir, zipPath,
            ("CLIPPY_FROM", extractDir),
            ("CLIPPY_BACKUP", backupDir));
    }

    internal static Process StartInstaller(string setupPath, string appDir) =>
        StartDetached(InstallCommand, appDir, setupPath);

    /// <summary>
    /// Runs a command in a windowless cmd that outlives this process. CreateNoWindow with
    /// UseShellExecute false is what yields a truly detached child; a visible cmd window would flash on
    /// screen at the worst possible moment.
    ///
    /// Paths go in as environment variables and are named, quoted, in the command. Written into a script
    /// they would be read in the console's code page, which is not UTF-8, and any path outside ASCII
    /// would point nowhere. Written into a command line, a % in a folder name would be expanded. The
    /// value of a variable is neither decoded nor expanded again, and inside quotes an ampersand or a
    /// caret is only a character. /v:off keeps the same true of an exclamation mark.
    /// </summary>
    private static Process StartDetached(
        string command, string appDir, string packagePath, params ReadOnlySpan<(string Name, string Value)> more)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            // /d: no AutoRun commands. /s: exactly the outer pair of quotes is removed, whatever is inside.
            Arguments = $"/d /e:on /v:off /s /c \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var app = Path.TrimEndingDirectorySeparator(appDir);
        startInfo.Environment["CLIPPY_EXE"] = Path.Combine(app, "Clippy.exe");
        // Never ends in a backslash, not even for the root of a drive: robocopy takes \" for a quote.
        startInfo.Environment["CLIPPY_APP"] = Path.Combine(app, ".");
        startInfo.Environment["CLIPPY_PACKAGE"] = packagePath;
        startInfo.Environment["CLIPPY_MARKER"] = SummaryMarkerPath;
        startInfo.Environment["CLIPPY_LOG"] = Path.Combine(LogPaths.LogsDirectory, "update.log");
        foreach (var (name, value) in more)
            startInfo.Environment[name] = value;

        return Process.Start(startInfo) ?? throw new InvalidOperationException("cmd.exe did not start");
    }

    /// <summary>
    /// Checks that this machine reaches the release server: the update check and one download. What is
    /// done with the files is covered by --test-config, which needs no network.
    /// </summary>
    public static async Task<int> RunSelfTest()
    {
        var failures = 0;
        Log("Running update self-test...");

        var info = await CheckForUpdateAsync();
        if (info.Problem is { } problem)
        {
            Console.WriteLine($"[FAIL] Update check: {problem}");
            failures++;
        }
        else
        {
            Console.WriteLine($"[ OK ] Update check answered (Available: {info.Available}, Tag: '{info.Tag}').");
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Clippy-App");
            var testUrl = "https://github.com/Mai-kun/Clippy/releases/download/v1.3.2/Clippy-Setup.exe";
            using var response = await client.GetAsync(testUrl, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is null or 0)
                throw new InvalidOperationException("Download response has zero or null ContentLength");

            Console.WriteLine($"[ OK ] Download test succeeded (ContentLength: {response.Content.Headers.ContentLength} bytes).");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] Download test: {ex.Message}");
            failures++;
        }

        Console.WriteLine(failures == 0 ? "UPDATE SELFTEST: OK" : $"UPDATE SELFTEST: FAILED ({failures})");
        return failures;
    }
}
