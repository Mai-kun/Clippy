using System.Runtime.InteropServices;

namespace Clippy;

/// <summary>
/// Audible answer to a request for a clip: it reached disk, or it did not.
///
/// The whole point is that the player is in a game and cannot see the console, so the feedback has
/// to arrive through the same headphones they are listening to. MessageBeep plays through the
/// default audio device's system-sound path, which needs no window, no UI thread and no extra
/// package -- SystemSounds would drag in a WinForms dependency this console app does not have.
///
/// Preference order in <see cref="PlayExportSaved"/>:
///   1. a config-supplied .wav file (PlaySoundW + SND_FILENAME),
///   2. the default sound compiled INTO this exe (assets\sounds\sound.wav, see Clippy.csproj;
///      PlaySoundW + SND_MEMORY over a pinned buffer -- no file on disk to lose, which matters for
///      a portable install),
///   3. MessageBeep, when neither of the above could be started.
/// Everything goes through winmm's async path: no window, no package, no extra thread.
/// <see cref="PlayNotSaved"/> has an embedded sound of its own and skips the first step.
/// </summary>
internal static partial class ExportNotification
{
    private const uint MB_ICONASTERISK = 0x00000040;
    private const uint MB_ICONHAND = 0x00000010;

    // PlaySound flags: SND_ASYNC returns immediately instead of blocking the export, SND_FILENAME
    // treats the first argument as a file path rather than an alias in the registry, SND_MEMORY
    // treats it as a pointer to a WAV image in memory, and SND_NODEFAULT stops a missing/invalid
    // sound from silently substituting the default system sound -- the fallback to MessageBeep
    // below is the one and only default path.
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;
    private const uint SND_FILENAME = 0x00020000;

    // The embedded sounds, loaded once and pinned for the life of the process. They are never released
    // on purpose: SND_ASYNC returns while winmm is still reading the buffer on another thread, so an
    // array that moves would cut the sound off. Two arrays of ~210 KB living forever are a cheaper
    // trade than tracking playback end. An empty one falls back to the beep.
    internal static readonly byte[] SavedSound = LoadEmbeddedSound("DefaultSound.wav");
    internal static readonly byte[] NotSavedSound = LoadEmbeddedSound("NotSavedSound.wav");

    private static byte[] LoadEmbeddedSound(string logicalName)
    {
        using var stream = typeof(ExportNotification).Assembly.GetManifestResourceStream(logicalName);
        if (stream is null)
            return [];
        var wav = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
        stream.ReadExactly(wav);
        return wav;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "MessageBeep")]
    private static partial uint MessageBeep(uint type);

    [System.Runtime.InteropServices.LibraryImport("winmm.dll", EntryPoint = "PlaySoundW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySoundW(string? pszSound, IntPtr hmod, uint fdwSound);

    // Same winmm entry point, but the first argument is a pointer to a WAV image in memory rather
    // than a path; a separate method name because LibraryImport's generated stub takes its name
    // from the C# method, so the two overloads cannot both be called PlaySoundW.
    [System.Runtime.InteropServices.LibraryImport("winmm.dll", EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PlaySoundWFromMemory(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    /// <summary>
    /// Starts a WAV image and returns at once; false when winmm will not play it. The array has to be a
    /// pinned one, and to live for as long as the sound lasts.
    /// </summary>
    internal static bool PlayFromMemory(byte[] pinnedWav) => pinnedWav.Length > 0 &&
        PlaySoundWFromMemory(Marshal.UnsafeAddrOfPinnedArrayElement(pinnedWav, 0), IntPtr.Zero, SND_ASYNC | SND_MEMORY | SND_NODEFAULT);

    /// <summary>
    /// The configured custom sound as a full path to a file that exists, or null when there is
    /// nothing to play: unset, blank, or pointing at a file that is not on disk. Null is what tells
    /// <see cref="PlayExportSaved"/> to use the embedded default sound instead, so a typo in the
    /// config yields the built-in sound rather than silence.
    ///
    /// A relative path is resolved against the executable's folder and not against the current
    /// directory: a tray app's working directory is wherever its shortcut started it, and a sound
    /// configured next to Clippy.exe must be found from anywhere.
    /// </summary>
    internal static string? ResolveCustomSound(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return null;

        var full = Path.GetFullPath(
            Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(AppContext.BaseDirectory, configured));

        return File.Exists(full) ? full : null;
    }

    /// <summary>
    /// Plays the export confirmation sound. Never throws and never blocks: a failure to play is not
    /// worth interrupting a recording, and everything here is asynchronous anyway.
    /// </summary>
    /// <param name="customSoundPath">
    /// Optional <c>CustomSoundPath</c> from the config; see <see cref="ResolveCustomSound"/> for how
    /// it is interpreted. Empty, unset or missing falls through to the embedded default sound.
    /// </param>
    /// <returns>
    /// True when a .wav actually started playing (custom file or embedded default), false when the
    /// sound had to degrade to -- or ended at -- the system beep. The export path ignores it.
    /// </returns>
    public static bool PlayExportSaved(string? customSoundPath = null) =>
        Play(customSoundPath, SavedSound, MB_ICONASTERISK);

    /// <summary>
    /// Plays the answer to a request that saved nothing, a lower sound than the other. It is not the
    /// user's own sound in any case: that one says that the clip is there.
    /// </summary>
    public static bool PlayNotSaved() => Play(null, NotSavedSound, MB_ICONHAND);

    private static bool Play(string? customSoundPath, byte[] embedded, uint beep)
    {
        try
        {
            // SND_ASYNC: returns before the file finishes playing, so the export thread is not held
            // for the length of the sound. A false return means winmm would not play it (corrupt
            // header, unsupported format) and -- with SND_NODEFAULT -- would stay silent, which is
            // exactly when we must keep going down the fallback chain instead of staying quiet.
            if (ResolveCustomSound(customSoundPath) is { } custom
                && PlaySoundW(custom, IntPtr.Zero, SND_ASYNC | SND_FILENAME | SND_NODEFAULT))
                return true;

            // No usable custom file: play the sound that lives inside this binary.
            if (PlayFromMemory(embedded))
                return true;

            // Neither the config file nor the embedded copy could be started.
            MessageBeep(beep);
            return false;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or DllNotFoundException
            or EntryPointNotFoundException)
        {
            // No system sounds available (a headless session, or a stripped-down Windows install).
            return false;
        }
    }
}
