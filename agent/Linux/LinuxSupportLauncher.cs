using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibraryRmm.Agent.LinuxDesktop;
using LibraryRmm.Support;

namespace LibraryRmm.Agent;

/// <summary>The signed-in X11 desktop that Linux support targets.</summary>
internal sealed record LinuxSupportTarget(string LoginSession, uint Uid, uint Gid, string UserName, string Display, string XAuthority, IReadOnlyDictionary<string, string> UserEnvironment)
{
    private static readonly Regex DisplayPattern = new(@"^:[0-9]{1,3}(\.[0-9]{1,2})?$", RegexOptions.CultureInvariant);

    /// <summary>The active local graphical session, or a clear refusal (Wayland, nobody signed in, root desktop).</summary>
    public static LinuxSupportTarget Find()
    {
        List<LinuxSessions.Session> sessions;
        try { sessions = LinuxSessions.List(); }
        catch (Exception exception) when (exception is IOException or TimeoutException or Win32Exception)
        { throw new SupportLaunchException("sessions_unavailable", "Signed-in desktops could not be listed (systemd-logind is required for Linux remote support).", exception); }
        var graphical = sessions.Where(session => session.Class == "user" && !session.Remote && session.Type is "x11" or "wayland" && session.State != "closing")
            .OrderByDescending(session => session.Active).ThenByDescending(session => session.Seat == "seat0").ToList();
        var selected = graphical.FirstOrDefault();
        if (selected is null)
        {
            if (sessions.Any(session => session.Class == "greeter"))
                throw new SupportLaunchException("nobody_signed_in", "Nobody is signed in to this Linux computer's desktop. Linux remote support shares a signed-in X11 desktop; the sign-in screen cannot be shared.");
            throw new SupportLaunchException("no_desktop", "No graphical desktop is signed in on this Linux computer, so there is no screen to share. Use the terminal instead.");
        }
        if (!selected.Active)
            throw new SupportLaunchException("desktop_not_active", $"{selected.Name}'s desktop is not the one on screen (user switching or a text console). Try again when it is active.");
        if (selected.Type == "wayland")
            throw new SupportLaunchException("wayland_unsupported", $"{selected.Name} is signed in to a Wayland desktop, which does not allow remote screen sharing by a service. At the sign-in screen choose an X11/Xorg session (for example \"Cinnamon\" instead of \"Cinnamon on Wayland\", or \"Ubuntu on Xorg\"), then try again.");
        if (selected.Uid == 0 || selected.Uid == uint.MaxValue)
            throw new SupportLaunchException("root_desktop", "The signed-in desktop belongs to root. Remote support does not share a root desktop.");
        var environment = UserEnvironmentFor(selected);
        var display = selected.Display.Length > 0 ? selected.Display : environment.GetValueOrDefault("DISPLAY", "");
        if (!DisplayPattern.IsMatch(display))
            throw new SupportLaunchException("display_unknown", $"The X11 display of {selected.Name}'s desktop could not be determined.");
        var home = environment.GetValueOrDefault("HOME") ?? PasswdEntry(selected.Uid)?.Home ?? "";
        var xauthority = environment.GetValueOrDefault("XAUTHORITY") ?? "";
        var candidates = new[] { xauthority, home.Length > 0 ? Path.Combine(home, ".Xauthority") : "", $"/run/user/{selected.Uid}/gdm/Xauthority" };
        xauthority = candidates.FirstOrDefault(path => ValidAuthority(path, selected.Uid)) ??
            throw new SupportLaunchException("xauthority_missing", $"The X11 authorization file of {selected.Name}'s desktop was not found, so the screen cannot be opened.");
        var passwd = PasswdEntry(selected.Uid) ?? throw new SupportLaunchException("user_unknown", $"The account of {selected.Name} (uid {selected.Uid}) could not be read.");
        environment["HOME"] = passwd.Home;
        return new LinuxSupportTarget(selected.Id, selected.Uid, passwd.Gid, selected.Name.Length > 0 ? selected.Name : passwd.Name, display, xauthority, environment);
    }

    private static bool ValidAuthority(string path, uint uid)
    {
        if (path.Length == 0 || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl)) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > 1024 * 1024) return false;
            var stat = LinuxNative.FindTool("stat");
            if (stat is null) return true;
            var (code, owner) = LinuxNative.RunTool(stat, ["-c", "%u", "--", path], 3000);
            return code == 0 && (owner.Trim() == uid.ToString(CultureInfo.InvariantCulture) || owner.Trim() == "0");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or Win32Exception) { return false; }
    }

    internal sealed record Passwd(string Name, uint Uid, uint Gid, string Home);
    internal static Passwd? PasswdEntry(uint uid)
    {
        var getent = LinuxNative.FindTool("getent");
        IEnumerable<string> lines = [];
        try
        {
            if (getent is not null)
            {
                var (code, output) = LinuxNative.RunTool(getent, ["passwd", uid.ToString(CultureInfo.InvariantCulture)], 5000);
                if (code == 0) lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
            if (!lines.Any()) lines = File.ReadLines("/etc/passwd");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or Win32Exception) { return null; }
        foreach (var line in lines)
        {
            var parts = line.Split(':');
            if (parts.Length >= 7 && uint.TryParse(parts[2], CultureInfo.InvariantCulture, out var id) && id == uid && uint.TryParse(parts[3], CultureInfo.InvariantCulture, out var gid))
                return new Passwd(parts[0], id, gid, parts[5]);
        }
        return null;
    }

    /// <summary>Desktop variables (DISPLAY, XAUTHORITY, D-Bus, runtime dir, language) of a process in that login session.</summary>
    private static Dictionary<string, string> UserEnvironmentFor(LinuxSessions.Session session)
    {
        string[] wanted = ["DISPLAY", "XAUTHORITY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR", "HOME", "LANG", "XDG_CURRENT_DESKTOP"];
        Dictionary<string, string>? best = null;
        var scanned = 0;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _) || ++scanned > 8192) continue;
            try
            {
                if (OwnerOf(directory) != session.Uid) continue;
                var raw = File.ReadAllBytes(Path.Combine(directory, "environ"));
                if (raw.Length > 1024 * 1024) continue;
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in Encoding.UTF8.GetString(raw).Split('\0'))
                {
                    var equals = item.IndexOf('=');
                    if (equals > 0) values.TryAdd(item[..equals], item[(equals + 1)..]);
                }
                if (values.GetValueOrDefault("XDG_SESSION_ID") != session.Id) continue;
                var found = wanted.Where(values.ContainsKey).ToDictionary(key => key, key => values[key], StringComparer.Ordinal);
                if (found.Values.Any(value => value.Length > 4096 || value.Any(char.IsControl))) continue;
                if (best is null || found.Count > best.Count) best = found;
                if (best.ContainsKey("XAUTHORITY") && best.ContainsKey("DBUS_SESSION_BUS_ADDRESS") && best.ContainsKey("DISPLAY")) break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return best ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    internal static uint OwnerOf(string procDirectory)
    {
        foreach (var line in File.ReadLines(Path.Combine(procDirectory, "status")))
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                var parts = line.Split((char[])['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                return parts.Length > 1 && uint.TryParse(parts[1], CultureInfo.InvariantCulture, out var uid) ? uid : uint.MaxValue;
            }
        return uint.MaxValue;
    }
}

/// <summary>
/// Root-service launcher for Linux remote support. One screen helper (this executable with --linux-support-engine, as
/// root, connected to the user's X11 display) and, when the administrator's policy asks for a notice or indicator, a
/// notice process as the signed-in user (--linux-support-notice). Both talk to the service over stdin/stdout; the service
/// relays the notice's decision to the screen helper and never captures the screen or sends input itself.
/// </summary>
public static class LinuxSupportLauncher
{
    private static readonly SemaphoreSlim LaunchGate = new(1, 1);
    private static LinuxSupportLease? active;
    public static bool HasActiveSession => active is { Finished: false };

    public static async Task<SupportLaunchResult> LaunchAsync(AgentConfiguration configuration, AgentApi api, AgentJob job, CancellationToken serviceStopping)
    {
        if (!AgentPlatform.IsLinux || !AgentPlatform.IsRoot)
            throw new SupportLaunchException("not_root", "Linux remote support must be started by the agent's root systemd service.");
        if (job.Kind != "remote_support" || !job.Payload.TryGetProperty("sessionId", out var idValue) ||
            !Guid.TryParseExact(idValue.GetString(), "D", out var id)) throw new InvalidDataException("Invalid support session job.");
        await LaunchGate.WaitAsync(serviceStopping);
        try
        {
            var replaced = false;
            if (active is { Finished: false } previous) { await previous.TerminateAsync(); replaced = true; }
            active = null;
            var executable = Environment.ProcessPath ?? throw new SupportLaunchException("companion_missing", "The agent executable path is unknown.");
            executable = LinuxNative.RealPath(executable);
            replaced |= EndStrayHelpers(executable) > 0;
            var target = LinuxSupportTarget.Find();
            // One request only. A lost claim/bootstrap must not lead to relaunch or replay.
            var grant = await api.SendAsync<SupportGrant>(HttpMethod.Post, $"support/{id:D}/claim", new { jobId = job.Id }, serviceStopping)
                ?? throw new InvalidDataException("Server did not return a support grant.");
            if (grant.SessionId != id.ToString("D")) throw new InvalidDataException("Support grant does not match the authorized job.");
            var noticeRequired = LinuxSupportLease.NoticeRequired(grant);
            var lease = await LinuxSupportLease.StartAsync(configuration, grant, target, executable, serviceStopping);
            active = lease;
            var prefix = replaced ? "The previous remote support helper on this computer was closed. " : "";
            return new SupportLaunchResult(grant.SessionId, target.UserName, prefix + (noticeRequired
                ? $"Screen helper started on {target.UserName}'s X11 desktop ({target.Display}, login session {target.LoginSession}); their desktop is shown only after the notice on it is approved or its countdown ends. Ctrl+Alt+Delete is not available on Linux."
                : $"Screen helper started on {target.UserName}'s X11 desktop ({target.Display}, login session {target.LoginSession}) without a notice or indicator, as configured. Ctrl+Alt+Delete is not available on Linux."));
        }
        finally { LaunchGate.Release(); }
    }

    /// <summary>Helpers left behind by a crashed or restarted service would otherwise keep a stale session alive.</summary>
    internal static int EndStrayHelpers(string executable)
    {
        var ended = 0;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid == Environment.ProcessId) continue;
            try
            {
                var cmdline = File.ReadAllText(Path.Combine(directory, "cmdline")).Split('\0');
                if (!cmdline.Contains("--linux-support-engine") && !cmdline.Contains("--linux-support-notice")) continue;
                if (new FileInfo(Path.Combine(directory, "exe")).LinkTarget != executable) continue;
                if (LinuxNative.kill(pid, 9) == 0) ended++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return ended;
    }

    internal static SupportLaunchException HandshakeFailure(int? exitCode, Exception? inner) => exitCode switch
    {
        null => new("helper_no_response", "The remote support helper started but did not connect to the agent within 20 seconds.", inner),
        6 => new("helper_failed", "The remote support helper refused to run with the wrong account.", inner),
        7 => new("helper_failed", "The remote support notice could not open a window on the user's desktop (GTK 3 is required).", inner),
        8 => new("helper_failed", "The remote support helper could not open the X11 display or its XTest/XRandR extensions.", inner),
        var code => new("helper_failed", $"The remote support helper started but exited before connecting to the agent (exit code {code}).", inner)
    };
}

/// <summary>One helper process and its private stdin/stdout channel. Lines are written one at a time.</summary>
internal sealed class LinuxHelperChannel : IDisposable
{
    private readonly SemaphoreSlim writing = new(1, 1);
    private int disposed;
    private LinuxHelperChannel(Process process) { Process = process; Reader = process.StandardOutput; Writer = process.StandardInput; }
    public Process Process { get; }
    public StreamReader Reader { get; }
    public StreamWriter Writer { get; }

    public static async Task<LinuxHelperChannel> StartAsync(ProcessStartInfo start, string bootstrapJson, CancellationToken serviceStopping)
    {
        start.UseShellExecute = false;
        start.RedirectStandardInput = true; start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(false); start.StandardOutputEncoding = new UTF8Encoding(false); start.StandardErrorEncoding = new UTF8Encoding(false);
        start.WorkingDirectory = "/";
        var process = Process.Start(start) ?? throw new SupportLaunchException("helper_failed", "The remote support helper could not be started.");
        var channel = new LinuxHelperChannel(process);
        channel.Writer.AutoFlush = true;
        _ = DrainErrorsAsync(process);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                var hello = await SupportPipeFraming.ReadLineAsync(channel.Reader, 64, timeout.Token);
                if (hello != "LIBRARY-RMM-SUPPORT/1") throw new InvalidDataException("Support helper handshake failed.");
                await channel.Writer.WriteLineAsync(bootstrapJson.AsMemory(), timeout.Token);
                if (await SupportPipeFraming.ReadLineAsync(channel.Reader, 64, timeout.Token) != "BOOTSTRAP-RECEIVED") throw new InvalidDataException("Support helper did not confirm bootstrap.");
                return channel;
            }
            catch (Exception exception) when (!serviceStopping.IsCancellationRequested && exception is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
            {
                int? exitCode = null;
                try { if (process.WaitForExit(500)) exitCode = process.ExitCode; } catch (InvalidOperationException) { }
                throw LinuxSupportLauncher.HandshakeFailure(exitCode, exception);
            }
        }
        catch { channel.Dispose(); throw; }
    }

    /// <summary>Helper diagnostics (GTK warnings and the like) are read and discarded so the pipe never fills.</summary>
    private static async Task DrainErrorsAsync(Process process)
    {
        var buffer = new char[4096];
        try { while (await process.StandardError.ReadAsync(buffer.AsMemory()) > 0) { } }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public bool Exited { get { try { return Process.HasExited; } catch (InvalidOperationException) { return true; } } }

    public async Task<bool> TryWriteAsync(string line, CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0) return false;
        try
        {
            await writing.WaitAsync(ct);
            try
            {
                if (Volatile.Read(ref disposed) != 0) return false;
                await Writer.WriteLineAsync(line.AsMemory(), ct); return true;
            }
            finally { writing.Release(); }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return false; }
    }

    public void Kill() { try { if (!Process.HasExited) Process.Kill(true); } catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { } }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Kill();
        try { Writer.Dispose(); } catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        try { Reader.Dispose(); } catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        Process.Dispose();
    }
}

/// <summary>The live helpers of one Linux support session and the service's relay between them.</summary>
internal sealed class LinuxSupportLease
{
    private readonly SupportGrant grant;
    private readonly LinuxSupportTarget target;
    private readonly string executable;
    private readonly LinuxHelperChannel engine;
    private readonly CancellationTokenSource lifetime;
    private readonly object sync = new();
    private LinuxHelperChannel? notice;
    private bool controllerConnected;
    private bool launchingNotice;
    private int noticeLaunches;
    private DateTimeOffset lastNoticeLaunch = DateTimeOffset.MinValue;
    private Task? monitor;
    private int finished;

    private LinuxSupportLease(SupportGrant grant, LinuxSupportTarget target, string executable, LinuxHelperChannel engine, CancellationToken serviceStopping)
    {
        this.grant = grant; this.target = target; this.executable = executable; this.engine = engine;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
    }

    public bool Finished => Volatile.Read(ref finished) != 0;
    public static bool NoticeRequired(SupportGrant grant) => grant.ApprovalRequired || grant.ShowSessionDetails;

    public static async Task<LinuxSupportLease> StartAsync(AgentConfiguration configuration, SupportGrant grant, LinuxSupportTarget target, string executable, CancellationToken serviceStopping)
    {
        var bootstrap = new SupportBootstrap(configuration.ServerUrl, grant, (int)target.Uid, Environment.ProcessId,
            SystemHelper: true, UserPresent: true, UserName: target.UserName, AllowInsecureLoopback: configuration.AllowInsecureLocalhost);
        bootstrap.Validate(DateTimeOffset.UtcNow);
        var start = new ProcessStartInfo(executable) { ArgumentList = { "--linux-support-engine" } };
        start.Environment["DISPLAY"] = target.Display;
        start.Environment["XAUTHORITY"] = target.XAuthority;
        start.Environment["LIBRARY_RMM_LOGIN_SESSION"] = target.LoginSession;
        var engine = await LinuxHelperChannel.StartAsync(start, JsonSerializer.Serialize(bootstrap, SupportBootstrap.Json), serviceStopping);
        var lease = new LinuxSupportLease(grant, target, executable, engine, serviceStopping);
        try { if (NoticeRequired(grant)) await lease.LaunchNoticeAsync(); }
        catch
        {
            lease.lifetime.Cancel(); engine.Dispose();
            throw;
        }
        lease.monitor = lease.RunAsync();
        return lease;
    }

    public async Task TerminateAsync()
    {
        lifetime.Cancel();
        engine.Kill();
        lock (sync) notice?.Kill();
        if (monitor is not null)
            try { await monitor.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
    }

    private async Task LaunchNoticeAsync()
    {
        var setpriv = LinuxNative.FindTool("setpriv") ?? throw new SupportLaunchException("setpriv_missing", "setpriv (util-linux) is required to show the support notice as the signed-in user.");
        var bootstrap = SupportNoticeBootstrap.From(grant, (int)target.Uid, Environment.ProcessId);
        bootstrap.Validate(DateTimeOffset.UtcNow);
        var start = new ProcessStartInfo(setpriv)
        {
            ArgumentList = { $"--reuid={target.Uid}", $"--regid={target.Gid}", "--init-groups", "--", executable, "--linux-support-notice" }
        };
        // A clean environment: only the desktop variables of the user's own session.
        start.Environment.Clear();
        foreach (var pair in target.UserEnvironment) start.Environment[pair.Key] = pair.Value;
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["USER"] = target.UserName; start.Environment["LOGNAME"] = target.UserName;
        start.Environment["DISPLAY"] = target.Display;
        start.Environment["XAUTHORITY"] = target.XAuthority;
        start.Environment["LIBRARY_RMM_LOGIN_SESSION"] = target.LoginSession;
        start.Environment["GDK_BACKEND"] = "x11";
        var channel = await LinuxHelperChannel.StartAsync(start, JsonSerializer.Serialize(bootstrap, SupportBootstrap.Json), lifetime.Token);
        bool connected;
        lock (sync)
        {
            if (lifetime.IsCancellationRequested) { channel.Dispose(); return; }
            notice?.Dispose(); notice = channel; connected = controllerConnected;
        }
        // setpriv execs the agent, so the notice keeps the PID that its X11 windows report in _NET_WM_PID.
        await engine.TryWriteAsync(JsonSerializer.Serialize(new { type = "notice", pid = channel.Process.Id }), lifetime.Token);
        await channel.TryWriteAsync(JsonSerializer.Serialize(new { type = "controller", connected }), lifetime.Token);
        _ = ReadNoticeAsync(channel);
    }

    private async Task RunAsync()
    {
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        expiry.CancelAfter(grant.ExpiresAt > DateTimeOffset.UtcNow ? grant.ExpiresAt - DateTimeOffset.UtcNow : TimeSpan.Zero);
        Task? requests = null;
        try
        {
            var exit = engine.Process.WaitForExitAsync(expiry.Token);
            requests = ReadEngineAsync(expiry.Token);
            while (!exit.IsCompleted)
            {
                if (!await engine.TryWriteAsync("SERVICE-ALIVE", expiry.Token)) break;
                LinuxHelperChannel? current; lock (sync) current = notice;
                if (current is not null) await current.TryWriteAsync("SERVICE-ALIVE", expiry.Token);
                var completed = await Task.WhenAny(exit, requests, Task.Delay(TimeSpan.FromSeconds(2), expiry.Token));
                if (completed == exit || completed == requests) break;
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lifetime.Cancel();
            engine.Kill();
            if (requests is not null)
                try { await requests.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or ObjectDisposedException) { }
            try
            {
                lock (sync) { notice?.Dispose(); notice = null; }
                engine.Dispose();
            }
            finally { Volatile.Write(ref finished, 1); }
        }
    }

    private async Task ReadEngineAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await SupportPipeFraming.ReadLineAsync(engine.Reader, SupportPipeMessages.MaximumLine, ct);
                if (line is null) return;
                var message = SupportPipeMessages.Parse(line, SupportPipeMessages.FromEngine);
                switch (message.Type)
                {
                    case "secureAttention":
                        await engine.TryWriteAsync(JsonSerializer.Serialize(new { type = "secureAttentionResult", requestId = message.Text("requestId"), success = false, message = "not_available" }), ct);
                        break;
                    case "controller":
                    {
                        LinuxHelperChannel? current;
                        lock (sync) { controllerConnected = message.Bool("connected"); current = notice; }
                        if (current is not null) await current.TryWriteAsync(JsonSerializer.Serialize(new { type = "controller", connected = message.Bool("connected") }), ct);
                        break;
                    }
                    case "needNotice":
                        StartNoticeAgain();
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidDataException or JsonException or ObjectDisposedException) { }
    }

    private void StartNoticeAgain()
    {
        lock (sync)
        {
            if (!NoticeRequired(grant) || launchingNotice || (notice is not null && !notice.Exited) || noticeLaunches >= 3 ||
                DateTimeOffset.UtcNow - lastNoticeLaunch < TimeSpan.FromSeconds(5)) return;
            launchingNotice = true; noticeLaunches++; lastNoticeLaunch = DateTimeOffset.UtcNow;
        }
        _ = Task.Run(async () =>
        {
            try { await LaunchNoticeAsync(); }
            catch (Exception exception) when (exception is SupportLaunchException or Win32Exception or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException) { }
            finally { lock (sync) launchingNotice = false; }
        });
    }

    private async Task ReadNoticeAsync(LinuxHelperChannel channel)
    {
        var ct = lifetime.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await SupportPipeFraming.ReadLineAsync(channel.Reader, SupportPipeMessages.MaximumLine, ct);
                if (line is null) return;
                var message = SupportPipeMessages.Parse(line, SupportPipeMessages.FromNotice);
                if (message.Type == "consent")
                {
                    var decision = message.Text("decision");
                    if (!SupportPipeMessages.Decisions.Contains(decision) || (decision == "unattended" && grant.ApprovalRequired)) return;
                    await engine.TryWriteAsync(JsonSerializer.Serialize(new
                    {
                        type = "userConsent", approved = message.Bool("approved"), control = message.Bool("control") && grant.RequestedControl, decision, userName = target.UserName
                    }), ct);
                    if (!message.Bool("approved")) return;
                }
                else
                {
                    var reason = message.Text("reason");
                    await engine.TryWriteAsync(JsonSerializer.Serialize(new { type = "stop", reason = SupportPipeMessages.NoticeStopReasons.Contains(reason) ? reason : "staff_closed" }), ct);
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or InvalidDataException or JsonException or ObjectDisposedException) { }
        finally
        {
            bool current;
            lock (sync) { current = ReferenceEquals(notice, channel); if (current) notice = null; }
            channel.Dispose();
            // The indicator and the person's ability to decline are gone, so the screen helper must not keep sharing their desktop.
            if (current && !ct.IsCancellationRequested) await engine.TryWriteAsync("{\"type\":\"noticeClosed\"}", ct);
        }
    }
}
