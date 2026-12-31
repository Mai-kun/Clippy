#if WINDOWS
using System.Numerics;
using System.Runtime.InteropServices;

namespace Clippy;

public sealed partial class TrayIcon
{
    internal enum Glyph { Short, Long, Pause, Play, Folder, Clip, Replay, Video, Audio, Hotkeys, Bell, Advanced, Update, Restart, Exit }

    // Sample on each opening. The hidden tray window may be on a different monitor than the taskbar.
    internal MenuIcons? CreateMenuIcons(uint dpi = 0, Func<bool?>? highContrast = null)
    {
        if (!config.TrayMenuIcons || (highContrast ?? WindowsMenuTheme.HighContrastEnabled)() != false)
            return null;
        if (dpi == 0 && GetCursorPos(out var point))
            dpi = GetDpiForWindow(WindowFromPoint(point));
        return new MenuIcons(dpi == 0 ? GetDpiForSystem() : dpi);
    }

    [LibraryImport("user32.dll")] private static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint window);

    // MIIM_BITMAP leaves the string, accelerator, state, selection and layout to Windows.
    // HMENU borrows these bitmaps until DestroyMenu. Only the popup thread owns this scope.
    internal sealed unsafe partial class MenuIcons(uint dpi) : IDisposable
    {
        private readonly int size = Math.Clamp((int)Math.Round(dpi / 6d), 16, 64);
        private readonly List<nint> bitmaps = new(14);

        internal void AddLast(nint menu, Glyph glyph)
        {
            var count = GetMenuItemCount(menu);
            if (count <= 0) return;

            // Top-down 32-bit BI_RGB DIB, allocated by GDI. No DC, HICON or font is needed.
            int* info = stackalloc int[10] { 40, size, -size, 0x00200001, 0, 0, 0, 0, 0, 0 };
            var bitmap = CreateDIBSection(0, info, 0, out var bits, 0, 0);
            if (bitmap == 0) return;
            bitmaps.Add(bitmap);
            if (bits == 0) return;
            Render(glyph, size, new Span<uint>((void*)bits, size * size));
            var item = new Item { Size = (uint)sizeof(Item), Mask = 0x80, Bitmap = bitmap };
            SetMenuItemInfoW(menu, (uint)(count - 1), 1, &item);
        }

        public void Dispose()
        {
            foreach (var bitmap in bitmaps)
                DeleteObject(bitmap);
            bitmaps.Clear();
        }

        // Original single-colour strokes on a 16-unit grid. (0,0) lifts the pen.
        private static ReadOnlySpan<byte> PathFor(Glyph glyph) => glyph switch
        {
            Glyph.Short => [3,2, 11,2, 14,5, 14,14, 2,14, 2,2, 3,2, 0,0, 5,2, 5,6, 10,6, 10,2, 0,0, 5,14, 5,10, 11,10, 11,14],
            Glyph.Long => [2,11, 2,14, 14,14, 14,11, 0,0, 8,2, 8,10, 0,0, 4,6, 8,10, 12,6],
            Glyph.Pause => [5,3, 5,13, 6,13, 6,3, 5,3, 0,0, 10,3, 10,13, 11,13, 11,3, 10,3],
            Glyph.Play => [4,2, 13,8, 4,14, 4,2],
            Glyph.Folder => [2,3, 6,3, 8,5, 14,5, 14,13, 2,13, 2,3],
            Glyph.Clip => [2,3, 14,3, 14,13, 2,13, 2,3, 0,0, 7,6, 10,8, 7,10, 7,6],
            Glyph.Replay => [2,3, 2,7, 6,7, 0,0, 2,7, 4,4, 7,3, 10,3, 13,5, 14,8, 13,11, 10,13, 6,13, 3,11, 0,0, 8,6, 8,9, 10,10],
            Glyph.Video => [2,4, 10,4, 10,12, 2,12, 2,4, 0,0, 10,7, 14,5, 14,11, 10,9],
            Glyph.Audio => [2,6, 5,6, 8,3, 8,13, 5,10, 2,10, 2,6, 0,0, 10,6, 11,8, 10,10, 0,0, 12,4, 14,7, 14,9, 12,12],
            Glyph.Hotkeys => [1,4, 15,4, 15,12, 1,12, 1,4, 0,0, 4,7, 5,7, 0,0, 8,7, 8,7, 0,0, 11,7, 12,7, 0,0, 5,10, 11,10],
            Glyph.Bell => [8,2, 8,3, 5,4, 4,6, 4,9, 2,11, 14,11, 12,9, 12,6, 11,4, 8,3, 0,0, 7,13, 8,14, 9,13],
            Glyph.Advanced => [2,5, 14,5, 0,0, 2,11, 14,11, 0,0, 6,3, 6,7, 0,0, 10,9, 10,13],
            Glyph.Update => [2,7, 5,4, 8,7, 0,0, 5,4, 5,11, 0,0, 9,9, 12,12, 15,9, 0,0, 12,5, 12,12],
            Glyph.Restart => [14,3, 14,7, 10,7, 0,0, 14,7, 12,4, 9,2, 6,2, 3,4, 2,8, 3,12, 6,14, 10,14, 13,12],
            Glyph.Exit => [3,3, 13,13, 0,0, 13,3, 3,13],
            _ => [],
        };

        // Rasterize directly at the target DPI. The neutral grey remains legible over both
        // Windows light and dark menus without guessing which appearance the OS will choose.
        internal static void Render(Glyph glyph, int size, Span<uint> pixels)
        {
            var path = PathFor(glyph);
            var scale = size / 16f;
            // At 96 DPI, a stroke on an integer coordinate straddles two pixel centers.
            // Keep at least one fully opaque pixel on the stroke for light and dark menus.
            var radius = Math.Max(1f, .8f * scale);
            pixels.Clear();
            for (var i = 2; i < path.Length; i += 2)
            {
                if (path[i - 2] == 0 || path[i] == 0) continue;
                var a = new Vector2(path[i - 2], path[i - 1]) * scale;
                var b = new Vector2(path[i], path[i + 1]) * scale;
                var segment = b - a;
                var length = Math.Max(1f, segment.LengthSquared());
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    var p = new Vector2(x + .5f, y + .5f) - a;
                    var t = Math.Clamp(Vector2.Dot(p, segment) / length, 0f, 1f);
                    var coverage = .5f + radius - (p - segment * t).Length();
                    if (coverage <= 0) continue;
                    var alpha = (uint)(255 * Math.Min(1, coverage));
                    var colour = (alpha << 24) | ((alpha / 2) * 0x010101u); // premultiplied BGRA
                    ref var pixel = ref pixels[y * size + x];
                    pixel = Math.Max(pixel, colour);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Item
        {
            internal uint Size, Mask, Type, State, Id;
            internal nint Submenu, Checked, Unchecked, Data, Text;
            internal uint Length;
            internal nint Bitmap;
        }

        [LibraryImport("user32.dll")] private static partial int GetMenuItemCount(nint menu);
        [LibraryImport("user32.dll")] private static partial int SetMenuItemInfoW(nint menu, uint index, int byPosition, Item* item);
        [LibraryImport("gdi32.dll")] private static partial nint CreateDIBSection(nint dc, int* info, uint usage, out nint bits, nint section, uint offset);
        [LibraryImport("gdi32.dll")] private static partial int DeleteObject(nint bitmap);
    }
}
#endif
