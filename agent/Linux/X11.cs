using System.Runtime.InteropServices;
using System.Text;

namespace LibraryRmm.Agent.LinuxDesktop;

/// <summary>
/// Minimal Xlib, XTest, XRandR and XFixes bindings for Linux remote support. Each Display connection is used by exactly
/// one thread (capture and input each open their own), so XInitThreads is not needed.
/// </summary>
internal static unsafe class X11
{
    private const string Lib = "libX11.so.6";
    private const string Tst = "libXtst.so.6";
    private const string RandR = "libXrandr.so.2";
    private const string Fixes = "libXfixes.so.3";

    public const int ZPixmap = 2;
    public const ulong AllPlanes = ulong.MaxValue;

    [DllImport(Lib)] public static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(Lib)] public static extern int XCloseDisplay(IntPtr display);
    [DllImport(Lib)] public static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(Lib)] public static extern int XDefaultScreen(IntPtr display);
    [DllImport(Lib)] public static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(Lib)] public static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(Lib)] public static extern IntPtr XGetImage(IntPtr display, IntPtr drawable, int x, int y, uint width, uint height, ulong planes, int format);
    [DllImport(Lib)] public static extern int XFree(IntPtr data);
    [DllImport(Lib)] public static extern int XFlush(IntPtr display);
    [DllImport(Lib)] public static extern int XSync(IntPtr display, bool discard);
    [DllImport(Lib)] public static extern byte XKeysymToKeycode(IntPtr display, ulong keysym);
    [DllImport(Lib)] public static extern int XQueryKeymap(IntPtr display, byte* keys);
    [DllImport(Lib)] public static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(Lib)] public static extern IntPtr XGetAtomName(IntPtr display, IntPtr atom);
    [DllImport(Lib)] public static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, long offset, long length, bool delete, IntPtr requestedType,
        out IntPtr actualType, out int actualFormat, out ulong items, out ulong bytesAfter, out IntPtr value);
    [DllImport(Lib)] public static extern bool XQueryPointer(IntPtr display, IntPtr window, out IntPtr root, out IntPtr child, out int rootX, out int rootY, out int winX, out int winY, out uint mask);
    [DllImport(Lib)] public static extern int XQueryTree(IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent, out IntPtr children, out uint count);
    [DllImport(Lib)] public static extern IntPtr XSetErrorHandler(IntPtr handler);
    [DllImport(Lib)] public static extern IntPtr XSetIOErrorHandler(IntPtr handler);

    [DllImport(Tst)] public static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, ulong delay);
    [DllImport(Tst)] public static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool press, ulong delay);
    [DllImport(Tst)] public static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool press, ulong delay);
    [DllImport(Tst)] public static extern bool XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major, out int minor);

    [DllImport(RandR)] public static extern IntPtr XRRGetMonitors(IntPtr display, IntPtr window, bool active, out int count);
    [DllImport(RandR)] public static extern void XRRFreeMonitors(IntPtr monitors);

    [DllImport(Fixes)] public static extern IntPtr XFixesGetCursorImage(IntPtr display);

    /// <summary>XImage (64-bit layout): width 0, height 4, data 16, depth 40, bytes_per_line 44, bits_per_pixel 48,
    /// red/green/blue masks 56/64/72, f.destroy_image 96.</summary>
    public readonly struct Image(IntPtr pointer)
    {
        public IntPtr Pointer { get; } = pointer;
        public int Width => *(int*)(Pointer + 0);
        public int Height => *(int*)(Pointer + 4);
        public byte* Data => *(byte**)(Pointer + 16);
        public int BytesPerLine => *(int*)(Pointer + 44);
        public int BitsPerPixel => *(int*)(Pointer + 48);
        public ulong RedMask => *(ulong*)(Pointer + 56);
        public ulong BlueMask => *(ulong*)(Pointer + 72);
        public void Destroy()
        {
            var destroy = *(delegate* unmanaged<IntPtr, int>*)(Pointer + 96);
            if (destroy != null) destroy(Pointer); else XFree(Pointer);
        }
    }

    public sealed record Monitor(string Id, int X, int Y, int Width, int Height, bool IsPrimary);

    /// <summary>Active monitors (XRandR 1.5); the whole screen when RandR monitors are unavailable.</summary>
    public static List<Monitor> Monitors(IntPtr display)
    {
        var monitors = new List<Monitor>();
        try
        {
            var list = XRRGetMonitors(display, XDefaultRootWindow(display), true, out var count);
            if (list != IntPtr.Zero)
            {
                try
                {
                    for (var index = 0; index < count && monitors.Count < 16; index++)
                    {
                        var item = list + index * 56;
                        var atom = *(IntPtr*)item;
                        var name = AtomName(display, atom) ?? $"monitor-{index}";
                        int x = *(int*)(item + 20), y = *(int*)(item + 24), width = *(int*)(item + 28), height = *(int*)(item + 32);
                        if (width > 0 && height > 0) monitors.Add(new Monitor(name, x, y, width, height, *(int*)(item + 8) != 0));
                    }
                }
                finally { XRRFreeMonitors(list); }
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { }
        if (monitors.Count == 0)
        {
            var screen = XDefaultScreen(display);
            monitors.Add(new Monitor("screen", 0, 0, XDisplayWidth(display, screen), XDisplayHeight(display, screen), true));
        }
        if (!monitors.Any(monitor => monitor.IsPrimary)) monitors[0] = monitors[0] with { IsPrimary = true };
        return monitors;
    }

    public static string? AtomName(IntPtr display, IntPtr atom)
    {
        if (atom == IntPtr.Zero) return null;
        var pointer = XGetAtomName(display, atom);
        if (pointer == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(pointer); } finally { XFree(pointer); }
    }

    /// <summary>A CARDINAL/WINDOW property of 32-bit format as integers (Xlib returns them as C longs).</summary>
    public static long[] LongProperty(IntPtr display, IntPtr window, IntPtr property, long maximum = 1024)
    {
        if (XGetWindowProperty(display, window, property, 0, maximum, false, IntPtr.Zero, out _, out var format, out var items, out _, out var value) != 0 || value == IntPtr.Zero)
            return [];
        try
        {
            if (format != 32) return [];
            var result = new long[(int)Math.Min(items, (ulong)maximum)];
            for (var index = 0; index < result.Length; index++) result[index] = *(long*)(value + index * 8);
            return result;
        }
        finally { XFree(value); }
    }

    /// <summary>Ignore protocol errors (a window closed between two calls) instead of exiting the process.</summary>
    public static void InstallErrorHandlers()
    {
        XSetErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, IntPtr, int>)&IgnoreError);
    }
    [UnmanagedCallersOnly] private static int IgnoreError(IntPtr display, IntPtr error) => 0;

    /// <summary>Browser KeyboardEvent.code → X keysym (layout-independent position where possible).</summary>
    public static readonly IReadOnlyDictionary<string, ulong> Keysyms = BuildKeysyms();
    private static Dictionary<string, ulong> BuildKeysyms()
    {
        var keys = new Dictionary<string, ulong>(StringComparer.Ordinal)
        {
            ["Enter"] = 0xff0d, ["NumpadEnter"] = 0xff8d, ["Escape"] = 0xff1b, ["Backspace"] = 0xff08, ["Tab"] = 0xff09, ["Space"] = 0x20,
            ["Delete"] = 0xffff, ["Insert"] = 0xff63, ["Home"] = 0xff50, ["End"] = 0xff57, ["PageUp"] = 0xff55, ["PageDown"] = 0xff56,
            ["ArrowLeft"] = 0xff51, ["ArrowUp"] = 0xff52, ["ArrowRight"] = 0xff53, ["ArrowDown"] = 0xff54,
            ["ShiftLeft"] = 0xffe1, ["ShiftRight"] = 0xffe2, ["ControlLeft"] = 0xffe3, ["ControlRight"] = 0xffe4,
            ["AltLeft"] = 0xffe9, ["AltRight"] = 0xffea, ["MetaLeft"] = 0xffeb, ["MetaRight"] = 0xffec,
            ["CapsLock"] = 0xffe5, ["NumLock"] = 0xff7f, ["ScrollLock"] = 0xff14,
            ["Minus"] = 0x2d, ["Equal"] = 0x3d, ["BracketLeft"] = 0x5b, ["BracketRight"] = 0x5d, ["Backslash"] = 0x5c,
            ["Semicolon"] = 0x3b, ["Quote"] = 0x27, ["Backquote"] = 0x60, ["Comma"] = 0x2c, ["Period"] = 0x2e, ["Slash"] = 0x2f,
            ["NumpadAdd"] = 0xffab, ["NumpadSubtract"] = 0xffad, ["NumpadMultiply"] = 0xffaa, ["NumpadDivide"] = 0xffaf, ["NumpadDecimal"] = 0xffae
        };
        for (var i = 0; i < 26; i++) keys["Key" + (char)('A' + i)] = (ulong)('a' + i);
        for (var i = 0; i < 10; i++) { keys["Digit" + i] = (ulong)('0' + i); keys["Numpad" + i] = (ulong)(0xffb0 + i); }
        for (var i = 1; i <= 12; i++) keys["F" + i] = (ulong)(0xffbd + i);
        return keys;
    }

    /// <summary>Opens the display named by $DISPLAY (with $XAUTHORITY) or throws a clear error.</summary>
    public static IntPtr Open()
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) throw new IOException("The X11 display could not be opened (DISPLAY=" + (Environment.GetEnvironmentVariable("DISPLAY") ?? "unset") + ").");
        return display;
    }

    public static string Describe(IntPtr display)
    {
        var builder = new StringBuilder();
        foreach (var monitor in Monitors(display)) builder.Append($"{monitor.Id}:{monitor.Width}x{monitor.Height}+{monitor.X}+{monitor.Y}{(monitor.IsPrimary ? "*" : "")} ");
        return builder.ToString().Trim();
    }
}
