using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LibraryRmm.Support;

namespace LibraryRmm.Agent.LinuxDesktop;

/// <summary>One thread with its own X11 connection. Capture and input each use one, so a slow capture never delays input.</summary>
internal sealed class XThread : IDisposable
{
    private readonly BlockingCollection<Action> work = new();
    private readonly Thread thread;
    private IntPtr display;

    public XThread(string name)
    {
        thread = new Thread(() =>
        {
            foreach (var item in work.GetConsumingEnumerable()) item();
            if (display != IntPtr.Zero) { X11.XCloseDisplay(display); display = IntPtr.Zero; }
        }) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    /// <summary>Only valid on this thread. Opens the display on first use.</summary>
    public IntPtr Display
    {
        get
        {
            if (display == IntPtr.Zero) display = X11.Open();
            return display;
        }
    }

    public Task<T> RunAsync<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            work.Add(() =>
            {
                try { completion.SetResult(operation()); }
                catch (Exception exception) { completion.SetException(exception); }
            });
        }
        catch (InvalidOperationException exception) { completion.SetException(exception); }
        return completion.Task;
    }

    public void Dispose()
    {
        work.CompleteAdding();
        thread.Join(TimeSpan.FromSeconds(2));
        work.Dispose();
    }
}

/// <summary>
/// Captures one monitor of the X11 screen into memory and encodes only the 64-pixel tiles that changed since the previous
/// frame ("RMF1", see <see cref="SupportFrameFormat"/>). Monitors wider than 1920 pixels are scaled down to 1920. Frames
/// are never written to disk. Runs on the capture <see cref="XThread"/> only.
/// </summary>
internal sealed unsafe class LinuxFrameEncoder
{
    public const int Tile = 64;
    private const int MaximumWidth = 1920;
    private const int MaximumFrameBytes = 900 * 1024;
    private readonly JpegEncoder jpeg = new();
    private int sourceWidth, sourceHeight, width, height;
    private byte[] current = [], previous = [];
    private bool hasPrevious;

    public IReadOnlyList<SupportRect> LastRects { get; private set; } = [];

    /// <summary>Captures <paramref name="monitor"/> and returns the frame to send, or null when nothing changed and no heartbeat is due.</summary>
    public byte[]? Next(IntPtr display, X11.Monitor monitor, uint seq, bool keyframe, bool heartbeat)
    {
        if (monitor.Width < 1 || monitor.Height < 1) throw new InvalidOperationException("The monitor has no area.");
        if (monitor.Width != sourceWidth || monitor.Height != sourceHeight) Reset(monitor.Width, monitor.Height);
        Grab(display, monitor);
        DrawCursor(display, monitor);
        var stride = width * 4;
        var full = new SupportRect(0, 0, width, height);
        var rects = keyframe || !hasPrevious ? [full] : Changed(stride);
        if (rects.Count > 0 && rects.Sum(rect => (long)rect.Area) > (long)width * height * 55 / 100) rects = [full];
        LastRects = rects;
        var surface = current;
        (current, previous) = (previous, current);
        hasPrevious = true;
        if (rects.Count == 0) return heartbeat ? SupportFrameFormat.Build(seq, width, height, false, []) : null;
        var repaint = rects.Count == 1 && rects[0] == full;
        var parts = Encode(surface, stride, rects, repaint ? 60 : 70, subsample: repaint);
        if (parts.Sum(part => part.Jpeg.Length) > MaximumFrameBytes)
        {
            parts = Encode(surface, stride, [full], 40, true); repaint = true;
            if (parts[0].Jpeg.Length > MaximumFrameBytes) parts = Encode(surface, stride, [full], 15, true);
        }
        return SupportFrameFormat.Build(seq, width, height, repaint, parts);
    }

    private List<(SupportRect Rect, byte[] Jpeg)> Encode(byte[] surface, int stride, IReadOnlyList<SupportRect> rects, int quality, bool subsample)
    {
        var parts = new List<(SupportRect, byte[])>(rects.Count);
        foreach (var rect in rects) parts.Add((rect, jpeg.Encode(surface, stride, rect.X, rect.Y, rect.Width, rect.Height, quality, subsample)));
        return parts;
    }

    private void Reset(int sourceW, int sourceH)
    {
        sourceWidth = sourceW; sourceHeight = sourceH;
        if (sourceW > MaximumWidth) { width = MaximumWidth; height = Math.Max(1, (int)Math.Round(sourceH * (double)MaximumWidth / sourceW)); }
        else { width = sourceW; height = sourceH; }
        current = new byte[width * height * 4]; previous = new byte[width * height * 4]; hasPrevious = false;
    }

    /// <summary>XGetImage of the monitor, converted to BGRX (and scaled down when needed) into <see cref="current"/>.</summary>
    private void Grab(IntPtr display, X11.Monitor monitor)
    {
        var pointer = X11.XGetImage(display, X11.XDefaultRootWindow(display), monitor.X, monitor.Y, (uint)monitor.Width, (uint)monitor.Height, X11.AllPlanes, X11.ZPixmap);
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("The X server returned no screen image.");
        var image = new X11.Image(pointer);
        try
        {
            if (image.BitsPerPixel != 32 || image.Width != monitor.Width || image.Height != monitor.Height)
                throw new InvalidOperationException($"Unsupported X11 screen format ({image.BitsPerPixel} bits per pixel). A 24/32-bit color desktop is required.");
            var swap = image.RedMask == 0xff; // RGBX instead of BGRX
            var source = image.Data;
            var sourceStride = image.BytesPerLine;
            fixed (byte* target = current)
            {
                if (width == monitor.Width)
                {
                    for (var y = 0; y < height; y++)
                    {
                        var from = (uint*)(source + y * sourceStride);
                        var to = (uint*)(target + y * width * 4);
                        if (!swap) Buffer.MemoryCopy(from, to, width * 4, width * 4);
                        else for (var x = 0; x < width; x++) { var value = from[x]; to[x] = (value & 0xff00ff00) | ((value & 0xff) << 16) | ((value >> 16) & 0xff); }
                    }
                }
                else
                {
                    // Box-filtered 2x2 sample at each scaled position: cheap, and keeps thin text readable.
                    for (var y = 0; y < height; y++)
                    {
                        var sy = Math.Min(monitor.Height - 2, (int)((long)y * monitor.Height / height));
                        var row0 = source + sy * sourceStride;
                        var row1 = row0 + sourceStride;
                        var to = target + y * width * 4;
                        for (var x = 0; x < width; x++)
                        {
                            var sx = Math.Min(monitor.Width - 2, (int)((long)x * monitor.Width / width)) * 4;
                            for (var channel = 0; channel < 3; channel++)
                            {
                                var sum = row0[sx + channel] + row0[sx + 4 + channel] + row1[sx + channel] + row1[sx + 4 + channel];
                                to[x * 4 + (swap ? 2 - channel : channel)] = (byte)(sum >> 2);
                            }
                            to[x * 4 + 3] = 255;
                        }
                    }
                }
            }
        }
        finally { image.Destroy(); }
    }

    /// <summary>Paints the pointer (XFixes cursor image, premultiplied ARGB) onto the captured picture.</summary>
    private void DrawCursor(IntPtr display, X11.Monitor monitor)
    {
        IntPtr cursor;
        try { cursor = X11.XFixesGetCursorImage(display); }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException) { return; }
        if (cursor == IntPtr.Zero) return;
        try
        {
            // XFixesCursorImage: short x, y; ushort width, height, xhot, yhot; ulong serial; ulong* pixels.
            int x = *(short*)cursor, y = *(short*)(cursor + 2), w = *(ushort*)(cursor + 4), h = *(ushort*)(cursor + 6);
            int hotX = *(ushort*)(cursor + 8), hotY = *(ushort*)(cursor + 10);
            var pixels = *(ulong**)(cursor + 24);
            if (pixels == null || w > 256 || h > 256) return;
            double scale = (double)width / monitor.Width;
            for (var row = 0; row < h; row++)
            {
                var screenY = y - hotY + row - monitor.Y;
                var targetY = (int)(screenY * scale);
                if (screenY < 0 || targetY < 0 || targetY >= height) continue;
                for (var column = 0; column < w; column++)
                {
                    var screenX = x - hotX + column - monitor.X;
                    var targetX = (int)(screenX * scale);
                    if (screenX < 0 || targetX < 0 || targetX >= width) continue;
                    var argb = (uint)pixels[row * w + column];
                    var alpha = argb >> 24;
                    if (alpha == 0) continue;
                    var index = (targetY * width + targetX) * 4;
                    var inverse = 255 - alpha;
                    current[index] = (byte)Math.Min(255, (argb & 0xff) + current[index] * inverse / 255);
                    current[index + 1] = (byte)Math.Min(255, ((argb >> 8) & 0xff) + current[index + 1] * inverse / 255);
                    current[index + 2] = (byte)Math.Min(255, ((argb >> 16) & 0xff) + current[index + 2] * inverse / 255);
                }
            }
        }
        finally { X11.XFree(cursor); }
    }

    private List<SupportRect> Changed(int stride)
    {
        int columns = (width + Tile - 1) / Tile, rows = (height + Tile - 1) / Tile;
        var dirty = new bool[columns * rows];
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * stride;
            var tileRow = y / Tile * columns;
            for (var column = 0; column < columns; column++)
            {
                if (dirty[tileRow + column]) continue;
                var start = rowStart + column * Tile * 4;
                var length = Math.Min(Tile, width - column * Tile) * 4;
                if (!current.AsSpan(start, length).SequenceEqual(previous.AsSpan(start, length))) dirty[tileRow + column] = true;
            }
        }
        return SupportFrameFormat.Merge(dirty, columns, rows, Tile, width, height);
    }
}

/// <summary>
/// Applies relayed mouse and keyboard input with XTest on the input <see cref="XThread"/>. Remote clicks and typing cannot
/// reach the sharing notice/indicator. Native Ctrl+Alt+Delete has no Linux equivalent and is never synthesized.
/// </summary>
internal sealed class LinuxInput(Func<X11.Monitor> selectedMonitor, Func<int> noticePid)
{
    private readonly HashSet<string> pressedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<int> pressedButtons = [];
    private IntPtr pidAtom, activeAtom;
    private long lastSecond;
    private int events;

    public static bool Available(IntPtr display) => X11.XTestQueryExtension(display, out _, out _, out _, out _);

    public void Apply(IntPtr display, SupportInput input)
    {
        var second = Environment.TickCount64 / 1000;
        if (second != lastSecond) { lastSecond = second; events = 0; }
        if (++events > 400) return;
        if (input.Action == "releaseAll") { ReleaseAll(display); return; }
        if (input.Action is "keyDown" or "keyUp")
        {
            var key = input.Key!;
            var up = input.Action == "keyUp";
            if (!up && IsNotice(display, ActiveWindow(display))) return;
            if (up && !pressedKeys.Contains(key)) return;
            if (!SendKey(display, key, up)) return;
            if (up) pressedKeys.Remove(key); else pressedKeys.Add(key);
            X11.XFlush(display);
            return;
        }
        var monitor = selectedMonitor();
        if (monitor.Width < 1 || monitor.Height < 1) return;
        var (x, y) = new SupportDisplayGeometry(monitor.Id, monitor.X, monitor.Y, monitor.Width, monitor.Height).MapNormalized(input.X!.Value, input.Y!.Value);
        X11.XTestFakeMotionEvent(display, -1, x, y, 0);
        if (input.Action != "move" && IsNotice(display, WindowAtPointer(display)) && !(input.Action == "up" && pressedButtons.Contains(input.Button!.Value)))
        {
            X11.XFlush(display);
            return;
        }
        switch (input.Action)
        {
            case "down":
                if (X11.XTestFakeButtonEvent(display, Button(input.Button!.Value), true, 0) != 0) pressedButtons.Add(input.Button.Value);
                break;
            case "up":
                if (pressedButtons.Remove(input.Button!.Value)) X11.XTestFakeButtonEvent(display, Button(input.Button.Value), false, 0);
                break;
            case "wheel":
                var delta = input.DeltaY!.Value;
                var button = delta > 0 ? 5u : 4u;
                for (var step = 0; step < Math.Clamp(Math.Abs(delta) / 100, 1, 10); step++)
                {
                    X11.XTestFakeButtonEvent(display, button, true, 0);
                    X11.XTestFakeButtonEvent(display, button, false, 0);
                }
                break;
        }
        X11.XFlush(display);
    }

    public void ReleaseAll(IntPtr display)
    {
        foreach (var key in pressedKeys) SendKey(display, key, true);
        pressedKeys.Clear();
        foreach (var button in pressedButtons) X11.XTestFakeButtonEvent(display, Button(button), false, 0);
        pressedButtons.Clear();
        X11.XFlush(display);
    }

    private static uint Button(int button) => button switch { 0 => 1u, 1 => 2u, 2 => 3u, _ => throw new ArgumentOutOfRangeException(nameof(button)) };

    private static bool SendKey(IntPtr display, string key, bool up)
    {
        if (!X11.Keysyms.TryGetValue(key, out var keysym)) return false;
        var code = X11.XKeysymToKeycode(display, keysym);
        return code != 0 && X11.XTestFakeKeyEvent(display, code, !up, 0) != 0;
    }

    private IntPtr ActiveWindow(IntPtr display)
    {
        if (activeAtom == IntPtr.Zero) activeAtom = X11.XInternAtom(display, "_NET_ACTIVE_WINDOW", false);
        var value = X11.LongProperty(display, X11.XDefaultRootWindow(display), activeAtom, 1);
        return value.Length == 1 ? (IntPtr)value[0] : IntPtr.Zero;
    }

    private static IntPtr WindowAtPointer(IntPtr display)
    {
        X11.XQueryPointer(display, X11.XDefaultRootWindow(display), out _, out var child, out _, out _, out _, out _, out _);
        return child;
    }

    /// <summary>Whether <paramref name="window"/> (a top-level or window-manager frame) belongs to the notice process.</summary>
    private bool IsNotice(IntPtr display, IntPtr window)
    {
        var pid = noticePid();
        if (pid <= 0 || window == IntPtr.Zero) return false;
        if (pidAtom == IntPtr.Zero) pidAtom = X11.XInternAtom(display, "_NET_WM_PID", false);
        return OwnedBy(display, window, pid, 0);
    }

    private unsafe bool OwnedBy(IntPtr display, IntPtr window, int pid, int depth)
    {
        var owner = X11.LongProperty(display, window, pidAtom, 1);
        if (owner.Length == 1) return owner[0] == pid;
        if (depth >= 3) return false;
        // Window managers reparent clients into frames: look at the frame's children.
        if (X11.XQueryTree(display, window, out _, out _, out var children, out var count) == 0 || children == IntPtr.Zero) return false;
        try
        {
            for (var index = 0; index < Math.Min(count, 64u); index++)
                if (OwnedBy(display, ((IntPtr*)children)[index], pid, depth + 1)) return true;
            return false;
        }
        finally { X11.XFree(children); }
    }

    /// <summary>Ctrl+Alt+Shift+F12 held down on the local keyboard (polled; works whatever window has focus).</summary>
    public static unsafe bool EmergencyKeysDown(IntPtr display)
    {
        var keys = stackalloc byte[32];
        X11.XQueryKeymap(display, keys);
        bool Down(ulong keysym)
        {
            var code = X11.XKeysymToKeycode(display, keysym);
            return code != 0 && (keys[code >> 3] & (1 << (code & 7))) != 0;
        }
        return (Down(0xffe3) || Down(0xffe4)) && (Down(0xffe9) || Down(0xffea) || Down(0xfe03)) && (Down(0xffe1) || Down(0xffe2)) && Down(0xffc9);
    }
}
