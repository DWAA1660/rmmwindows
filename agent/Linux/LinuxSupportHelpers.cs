using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LibraryRmm.Agent.LinuxDesktop;
using LibraryRmm.Support;

namespace LibraryRmm.Agent;

/// <summary>Entry points of the Linux support helper processes (the agent executable started by the root service).</summary>
internal static class LinuxSupportHelpers
{
    [DllImport("libc")] private static extern int getppid();
    [DllImport("libc")] private static extern uint getuid();

    /// <summary>
    /// The private channel is the process's own stdin/stdout, created by the service. Exit codes: 2 wrong platform,
    /// 3 not started by the agent service, 4 bad bootstrap, 5 identity mismatch, 6 wrong account, 7 no GTK display,
    /// 8 no X11 display, 10 other failure. Bootstrap contents and credentials are never logged.
    /// </summary>
    private static int Run(bool engine)
    {
        if (!OperatingSystem.IsLinux()) return 2;
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            using var reader = new StreamReader(input, new UTF8Encoding(false), false, 4096);
            using var writer = new StreamWriter(output, new UTF8Encoding(false), 4096) { AutoFlush = true, NewLine = "\n" };
            using var bootstrapTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var servicePid = getppid();
            writer.WriteLine("LIBRARY-RMM-SUPPORT/1");
            var line = SupportPipeFraming.ReadLineAsync(reader, 8192, bootstrapTimeout.Token).GetAwaiter().GetResult();
            if (line is null || line.Length > 8192) return 4;
            var loginSession = Environment.GetEnvironmentVariable("LIBRARY_RMM_LOGIN_SESSION") ?? "";
            if (engine)
            {
                var bootstrap = JsonSerializer.Deserialize<SupportBootstrap>(line, SupportBootstrap.Json) ?? throw new InvalidDataException("Missing support bootstrap.");
                bootstrap.Validate(DateTimeOffset.UtcNow);
                // Only the agent service (our parent) may start the screen helper, and it runs as root.
                if (bootstrap.ServiceProcessId != servicePid) return 3;
                if (!AgentPlatform.IsRoot || !bootstrap.SystemHelper) return 6;
                try
                {
                    // Fail before the handshake completes when the desktop cannot be opened, so the operator gets a clear reason.
                    X11.XCloseDisplay(X11.Open());
                }
                catch (Exception exception) when (exception is IOException or DllNotFoundException or EntryPointNotFoundException) { return 8; }
                writer.WriteLine("BOOTSTRAP-RECEIVED");
                using var session = new LinuxSupportEngine(bootstrap, reader, writer, loginSession);
                session.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            // The notice exists only as the signed-in (non-root) user and holds no relay credential.
            var notice = JsonSerializer.Deserialize<SupportNoticeBootstrap>(line, SupportBootstrap.Json) ?? throw new InvalidDataException("Missing support notice.");
            notice.Validate(DateTimeOffset.UtcNow);
            if (notice.ServiceProcessId != servicePid) return 3;
            if (AgentPlatform.IsRoot || getuid() != (uint)notice.UserSessionId) return 6;
            writer.WriteLine("BOOTSTRAP-RECEIVED");
            return LinuxNotice.Run(notice, reader, writer, loginSession);
        }
        catch (DllNotFoundException) { return engine ? 8 : 7; }
        catch
        {
            // Do not log bootstrap contents or scoped credentials. Failure cannot approve capture.
            return 10;
        }
    }

    public static int RunEngine() => Run(engine: true);
    public static int RunNotice() => Run(engine: false);

    /// <summary>
    /// Manual developer check on the current X11 desktop ($DISPLAY): enumerate monitors, encode one keyframe and one
    /// unchanged frame in memory. Nothing is sent anywhere; the keyframe is written to a file only when the developer
    /// passes --save-keyframe PATH for their own screen.
    /// </summary>
    public static int DesktopSmokeTest(string[] args)
    {
        string? save = args.Length == 2 && args[0] == "--save-keyframe" ? args[1] : null;
        if (args.Length != 0 && save is null) { Console.Error.WriteLine("usage: --linux-desktop-smoke-test [--save-keyframe PATH]"); return 2; }
        var display = X11.Open();
        try
        {
            X11.InstallErrorHandlers();
            var monitors = X11.Monitors(display);
            var encoder = new LinuxFrameEncoder();
            var watch = Stopwatch.StartNew();
            var keyframe = encoder.Next(display, monitors[0], 1, keyframe: true, heartbeat: false);
            var first = watch.ElapsedMilliseconds; watch.Restart();
            var unchanged = encoder.Next(display, monitors[0], 2, keyframe: false, heartbeat: true);
            var changed = string.Join(" ", encoder.LastRects.Select(rect => $"{rect.Width}x{rect.Height}@{rect.X},{rect.Y}"));
            var xtest = LinuxInput.Available(display);
            var emergency = LinuxInput.EmergencyKeysDown(display);
            Console.WriteLine($"display={Environment.GetEnvironmentVariable("DISPLAY")} monitors=[{X11.Describe(display)}] xtest={xtest} keyframeBytes={keyframe?.Length ?? 0} keyframeMs={first} nextFrameBytes={unchanged?.Length ?? 0} nextFrameMs={watch.ElapsedMilliseconds} emergencyKeysDown={emergency} changed=[{changed}]");
            if (save is not null && keyframe is not null)
            {
                // The keyframe holds one JPEG after the 14-byte header and one 12-byte rectangle entry.
                var length = BitConverter.ToInt32(keyframe, 14 + 8);
                File.WriteAllBytes(save, keyframe.AsSpan(26, length).ToArray());
            }
            return keyframe is { Length: > 26 } && xtest && !emergency ? 0 : 1;
        }
        finally { X11.XCloseDisplay(display); }
    }
}
