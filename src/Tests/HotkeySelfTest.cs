#if WINDOWS
namespace Clippy;

/// <summary>The hotkeys without a keyboard: what the hook would report is handed to its handler.</summary>
internal static class HotkeySelfTest
{
    /// <summary>
    /// The keypad as Windows reports it: virtual key, scan code, flags. The second value of each pair is
    /// what Num Lock off or a held Shift turns the key into.
    /// </summary>
    public static void NumPadKeys()
    {
        (int Vk, int Scan, int Shifted)[] keys =
        [
            (0x60, 0x52, 0x2D), (0x61, 0x4F, 0x23), (0x62, 0x50, 0x28), (0x63, 0x51, 0x22), (0x64, 0x4B, 0x25),
            (0x65, 0x4C, 0x0C), (0x66, 0x4D, 0x27), (0x67, 0x47, 0x24), (0x68, 0x48, 0x26), (0x69, 0x49, 0x21),
        ];
        const int extended = 0x01, injected = 0x10, up = 0x80;
        foreach (var (vk, scan, shifted) in keys)
        {
            Expect(HotkeyService.KeyOf(vk, scan, 0), vk, $"NumPad{vk - 0x60} with Num Lock on");
            Expect(HotkeyService.KeyOf(shifted, scan, 0), vk, $"NumPad{vk - 0x60} with Num Lock off");
            Expect(HotkeyService.KeyOf(shifted, scan, up), vk, $"NumPad{vk - 0x60} let go with Num Lock off");
            if (vk != 0x65) // there is no other key 5 of that kind
                Expect(HotkeyService.KeyOf(shifted, scan, extended), shifted, $"the key {shifted:X2} that is not on the keypad");
        }

        Expect(HotkeyService.KeyOf(0x78, 0x43, 0), 0x78, "F9");
        Expect(HotkeyService.KeyOf(0x65, 0, injected), 0x65, "NumPad5 sent by a program, without a scan code");
        Expect(HotkeyService.KeyOf(0xE7, 'L', injected), 0xE7, "a capital L typed by a program");
        Expect(HotkeyService.KeyOf(0x6B, 0x4E, 0), 0x6B, "plus on the keypad");
        Expect(HotkeyService.KeyOf(0x6D, 0x4A, 0), 0x6D, "minus on the keypad");
    }

    /// <summary>
    /// The events Windows sends for a held key, fed to the hook's own handler with a made-up clock. No
    /// hook is installed and no key is sent, so this is safe to run on a desktop somebody is using.
    /// </summary>
    public static void HeldKeys()
    {
        const int down = 0x0100, up = 0x0101, sysDown = 0x0104, sysUp = 0x0105;
        const int f7 = 0x76, f8 = 0x77, f9 = 0x78;

        var saved = new List<double>();
        using var exported = new AutoResetEvent(false);
        var config = new ClippyConfig();
        var hotkeys = new HotkeyService(seconds =>
        {
            lock (saved)
                saved.Add(seconds);
            exported.Set();
        }, config);
        hotkeys.StartWorker();

        long now = 1_000_000;
        void Press(int message, int vk) => hotkeys.OnKey(message, vk, now);
        int Saved()
        {
            lock (saved)
                return saved.Count;
        }

        // A busy machine may take its time over a clip; one too many gets a moment to show up.
        void ExpectSaved(int count, string label)
        {
            SpinWait.SpinUntil(() => Saved() >= count, TimeSpan.FromSeconds(10));
            while (exported.WaitOne(60)) { }
            Expect(Saved(), count, label);
        }

        // Given time to export between repeats, as a real hold does: repeats that arrive during an
        // export collapse into one and would hide the problem.
        void Hold(int message, int vk)
        {
            Press(message, vk);
            now += 1000; // the longest initial delay Windows offers
            for (var i = 0; i < 20; i++, now += 33)
            {
                Press(message, vk);
                exported.WaitOne(5);
            }
        }

        Hold(down, f8);
        ExpectSaved(1, "clips from one held key");
        Press(up, f8);
        now += 50;
        Press(down, f8);
        ExpectSaved(2, "clips after releasing and pressing again");
        Press(up, f8);

        // With Alt held the messages are the SYS ones.
        now += 50;
        Hold(sysDown, f8);
        ExpectSaved(3, "clips from Alt and a held key");
        Press(sysUp, f8);
        now += 50;
        Press(down, f8);
        ExpectSaved(4, "clips after Alt+key and the key again");

        // That last key-up never arrives, as when the lock screen takes the keyboard.
        now += 5000;
        Press(down, f8);
        ExpectSaved(5, "clips after a lost key-up");
        Press(up, f8);

        // Rebinding to a key that is being held must neither fire on its repeats nor leave it stuck.
        Press(down, f7);
        config.ShortClipHotkey = "F7";
        hotkeys.Rebind(config);
        now += 33;
        Press(down, f7);
        ExpectSaved(5, "clips from repeats of a key bound while held");
        Press(up, f7);
        now += 33;
        Press(down, f7);
        ExpectSaved(6, "clips from the new key");
        Press(down, f8);
        ExpectSaved(6, "clips from the old key");
        Press(down, f9);
        ExpectSaved(7, "clips from the other key while one is held");
        lock (saved)
            Expect((int)saved[^1], 180, "length of the long clip");
        Press(up, f9);

        // The same key for both lengths, spelled differently: the short clip is the documented winner.
        config.ShortClipHotkey = "f9";
        hotkeys.Rebind(config);
        now += 33;
        Press(down, f9);
        ExpectSaved(8, "clips from a key bound to both lengths");
        lock (saved)
            Expect((int)saved[^1], 30, "length of the clip from a key bound to both");

        Console.WriteLine("       a held key, Alt+key, a lost key-up and a rebind: one clip per press");
    }

    private static void Expect(int actual, int expected, string label)
    {
        if (actual != expected)
            throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
    }
}
#endif
