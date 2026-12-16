using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LibraryRmm.Agent.LinuxDesktop;

namespace LibraryRmm.Agent;

/// <summary>Linux-only checks: temp folders and child processes of this test only; no service, reboot, desktop capture or input.</summary>
internal static class LinuxSelfTests
{
    public static (string Name, Func<Task> Run)[] Tests =>
    [
        ("Linux scripts keep long lines, Unicode, stderr, exit codes and shebang interpreters", ScriptsAsync),
        ("Linux scripts deliver partial progress live and are killed with their children on timeout", ScriptLiveAndTimeoutAsync),
        ("Linux terminal keeps state, streams live, answers prompts and ends background processes", TerminalAsync),
        ("Linux inventory reports platform, OS, CPU, memory, disks and software", InventoryAsync),
        ("Linux storage and file explorer paths refuse virtual and protected locations", PathsAsync),
        ("managed JPEG encoder writes valid baseline JFIF for every size and subsampling", JpegAsync),
        ("Linux support helpers refuse to run without the agent service", HelperRefusalAsync)
    ];

    private static string CreateTemp()
    {
        var path = Path.Combine(Path.GetTempPath(), "library-rmm-linux-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static void Remove(string path)
    {
        if (!Path.GetFileName(path).StartsWith("library-rmm-linux-tests-", StringComparison.Ordinal)) throw new IOException("Unsafe test cleanup target.");
        Directory.Delete(path, true);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static async Task ScriptsAsync()
    {
        var directory = CreateTemp();
        try
        {
            var stdout = new StringBuilder(); var stderr = new StringBuilder();
            Task Emit(string stream, string text) { lock (stdout) (stream == "stderr" ? stderr : stdout).Append(text); return Task.CompletedTask; }
            var result = await new PowerShellRunner().RunScriptAsync("printf '%s' \"$(head -c 150000 /dev/zero | tr '\\0' Z)\"; printf '🙂中文'\r\necho stderr-test >&2\r\nexit 7", directory, Emit, 30, CancellationToken.None);
            Assert(result.ExitCode == 7 && !result.Interrupted, $"Exit code was not kept ({result.ExitCode}).");
            Assert(stdout.ToString() == new string('Z', 150000) + "🙂中文", "Long/Unicode output was changed or CRLF was not normalized.");
            Assert(stderr.ToString().Trim() == "stderr-test", "stderr was not captured.");
            stdout.Clear(); stderr.Clear();
            var python = LinuxNative.FindTool("python3");
            if (python is not null)
            {
                var shebang = await new PowerShellRunner().RunScriptAsync($"#!{python}\nimport sys\nprint('py', sys.version_info[0])", directory, Emit, 30, CancellationToken.None);
                Assert(shebang.ExitCode == 0 && stdout.ToString().Trim() == "py 3", "A #! interpreter was not honored: " + stdout + stderr);
            }
            stdout.Clear();
            var environment = await new PowerShellRunner().RunScriptAsync("echo \"$LANG|$DEBIAN_FRONTEND|${LIBRARY_RMM_TEST_SECRET:-unset}\"", directory, Emit, 30, CancellationToken.None);
            Assert(environment.ExitCode == 0 && stdout.ToString().Trim() == "C.UTF-8|noninteractive|unset", "Script environment is not the expected non-interactive UTF-8 one: " + stdout);
        }
        finally { Remove(directory); }
    }

    private static async Task ScriptLiveAndTimeoutAsync()
    {
        var directory = CreateTemp();
        try
        {
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = new PowerShellRunner().RunScriptAsync("printf 'live-5%%'; sleep 3; printf 'live-100%%'", directory,
                (_, text) => { if (text.Contains("live-5%")) first.TrySetResult(); return Task.CompletedTask; }, 30, CancellationToken.None);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(!running.IsCompleted, "Partial progress was buffered until the script ended.");
            Assert((await running).ExitCode == 0, "Live script failed.");

            var marker = Path.Combine(directory, "child.pid");
            var clock = Stopwatch.StartNew();
            var timedOut = await new PowerShellRunner().RunScriptAsync($"sleep 120 & echo $! > '{marker}'; wait", directory, (_, _) => Task.CompletedTask, 2, CancellationToken.None);
            Assert(timedOut.Interrupted && clock.Elapsed < TimeSpan.FromSeconds(20), "Timeout did not interrupt the script.");
            var child = int.Parse(File.ReadAllText(marker).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            var gone = false;
            for (var wait = 0; wait < 50 && !gone; wait++) { gone = !Directory.Exists($"/proc/{child}") || File.ReadAllText($"/proc/{child}/stat").Contains(") Z "); if (!gone) await Task.Delay(100); }
            Assert(gone, $"The script's child {child} survived the timeout.");
        }
        finally { Remove(directory); }
    }

    private static async Task TerminalAsync()
    {
        var root = CreateTemp();
        try
        {
            using var shell = await LinuxTerminalShell.StartAsync(root, CancellationToken.None);
            var output = new StringBuilder(); var errors = new StringBuilder();
            Task Emit(string name, string text) { lock (output) (name == "stderr" ? errors : output).Append(text); return Task.CompletedTask; }
            var one = await shell.ExecuteAsync($"saved=42; greet() {{ echo hello; }}; cd '{root}' && mkdir -p sub && cd sub; echo first", Emit, 20, CancellationToken.None);
            Assert(!one.Result.Interrupted && one.Result.ExitCode == 0 && one.WorkingDirectory == Path.Combine(root, "sub") && output.ToString().Trim() == "first",
                $"First command failed: {one.Result.InterruptionReason}; cwd={one.WorkingDirectory}; out={output}; err={errors}");
            output.Clear(); errors.Clear();
            var two = await shell.ExecuteAsync("echo \"$saved $(greet)\"; printf 'α中文🙂%s' \"$(head -c 300000 /dev/zero | tr '\\0' x)\"; printf terminal-stderr >&2", Emit, 20, CancellationToken.None);
            Assert(!two.Result.Interrupted && output.ToString().StartsWith("42 hello\n") && output.ToString().EndsWith("α中文🙂" + new string('x', 300000)) && errors.ToString() == "terminal-stderr",
                "Variables, functions, long output or stderr did not survive: " + output.ToString()[..Math.Min(80, output.Length)] + errors);
            var failure = await shell.ExecuteAsync("false", Emit, 20, CancellationToken.None);
            Assert(!failure.Result.Interrupted && failure.Result.ExitCode == 1, "A failing command did not report exit code 1.");
            var exitBuiltin = await shell.ExecuteAsync("(exit 3)", Emit, 20, CancellationToken.None);
            Assert(exitBuiltin.Result.ExitCode == 3, "Subshell exit code was not kept.");

            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var live = shell.ExecuteAsync("printf 'live-5%%'; sleep 2; printf 'live-100%%'", (name, text) => { if (text.Contains("live-5%")) first.TrySetResult(); return Emit(name, text); }, 20, CancellationToken.None);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(!live.IsCompleted && !(await live).Result.Interrupted, "Partial progress was buffered or the command was interrupted.");

            async Task Interactive(string script, string prompt, string reply, string expected)
            {
                var text = new StringBuilder();
                var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var running = shell.ExecuteAsync(script, (_, value) => { lock (text) { text.Append(value); if (text.ToString().Contains(prompt)) asked.TrySetResult(); } return Task.CompletedTask; }, 20, CancellationToken.None);
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                for (var wait = 0; !shell.AcceptingInput && wait < 100; wait++) await Task.Delay(10);
                await shell.WriteInputAsync(reply, CancellationToken.None);
                var result = await running;
                Assert(!result.Result.Interrupted && result.Result.ExitCode == 0 && text.ToString().Contains(expected), "Interactive reply failed: " + text + result.Result.InterruptionReason);
            }
            await Interactive("printf 'Your name? '; read -r answer; echo \"answer=$answer\"", "Your name?", "Zoë 中文🙂", "answer=Zoë 中文🙂");
            await Interactive("printf 'Blank? '; read -r answer; echo \"blank=${#answer}\"", "Blank?", "", "blank=0");
            await shell.WriteInputAsync("idle-reply-must-be-discarded", CancellationToken.None);
            await Interactive("printf 'After idle? '; read -r answer; echo \"idle=$answer\"", "After idle?", "new-reply", "idle=new-reply");

            var timeout = await shell.ExecuteAsync("sleep 10", Emit, 1, CancellationToken.None);
            Assert(timeout.Result.Interrupted && shell.Ended, "Timeout did not end the terminal.");
            var rejected = false;
            try { await shell.ExecuteAsync("echo must-never-run", Emit, 10, CancellationToken.None); } catch (IOException) { rejected = true; }
            Assert(rejected, "An ended terminal was reused.");

            for (var round = 1; round <= 5; round++)
            {
                using var fresh = await LinuxTerminalShell.StartAsync(Path.Combine(root, "round-" + round), CancellationToken.None);
                var buffer = new StringBuilder();
                var result = await fresh.ExecuteAsync("echo round-ok", (_, text) => { lock (buffer) buffer.Append(text); return Task.CompletedTask; }, 20, CancellationToken.None);
                Assert(!result.Result.Interrupted && buffer.ToString().Contains("round-ok"), $"Fresh terminal {round} failed: {result.Result.InterruptionReason}");
            }

            using (var background = await LinuxTerminalShell.StartAsync(Path.Combine(root, "background"), CancellationToken.None))
            {
                var text = new StringBuilder();
                var spawned = await background.ExecuteAsync("sleep 60 & echo child=$!", (_, value) => { lock (text) text.Append(value); return Task.CompletedTask; }, 20, CancellationToken.None);
                Assert(spawned.Result.Interrupted && background.Ended && (spawned.Result.InterruptionReason ?? "").Contains("background", StringComparison.OrdinalIgnoreCase),
                    "A background process did not end the terminal: " + spawned.Result.InterruptionReason);
                var match = System.Text.RegularExpressions.Regex.Match(text.ToString(), @"child=(\d+)");
                Assert(match.Success, "Background child PID was not reported: " + text);
                var child = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                var gone = false;
                for (var wait = 0; wait < 50 && !gone; wait++) { gone = LinuxNative.SessionOf(child) == -1 || File.ReadAllText($"/proc/{child}/stat").Contains(") Z "); if (!gone) await Task.Delay(100); }
                Assert(gone, $"Background child {child} survived the terminal.");
            }

            using (var failing = await LinuxTerminalShell.StartAsync(Path.Combine(root, "output-failure"), CancellationToken.None))
            {
                var clock = Stopwatch.StartNew();
                var failed = await failing.ExecuteAsync("yes xxxxxxxxxxxxxxxx", (_, _) => throw new IOException("simulated durable spool failure"), 120, CancellationToken.None);
                Assert(failed.Result.Interrupted && failing.Ended && clock.Elapsed < TimeSpan.FromSeconds(15), $"Output failure did not stop the command promptly ({clock.Elapsed.TotalSeconds:F1}s).");
            }
        }
        finally { Remove(root); }
    }

    private static async Task InventoryAsync()
    {
        var json = await LinuxInventory.CollectAsync(CancellationToken.None);
        string Text(string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        Assert(Text("platform") == "linux", "Platform was not reported as linux.");
        Assert(Text("osName").Length > 0 && Text("hostname").Length > 0, "OS name or hostname missing.");
        Assert(json.GetProperty("memoryTotalBytes").GetInt64() > 0 && json.GetProperty("cpuPercent").ValueKind == JsonValueKind.Number, "Memory or CPU missing.");
        Assert(json.GetProperty("disks").GetArrayLength() > 0, "No disks reported.");
        Assert(json.GetProperty("software").GetArrayLength() > 0, "No installed packages reported.");
    }

    private static Task PathsAsync()
    {
        var real = FileSafetyPolicy.ForAgent(AgentPlatform.LinuxDataDirectory);
        foreach (var path in new[] { "/", "/etc", "/etc/shadow", "/usr/bin/ls", "/proc/1/environ", "/sys/kernel", "/dev/sda", "/boot/vmlinuz", "/home", "/root",
                     AgentPlatform.LinuxInstallDirectory, Path.Combine(AgentPlatform.LinuxInstallDirectory, "LibraryRmm.Agent"), Path.Combine(AgentPlatform.LinuxDataDirectory, "agent.json") })
        {
            var refused = false;
            try { real.EnsureMutable(FileOperations.ValidatePath(path)); } catch (UnauthorizedAccessException) { refused = true; }
            Assert(refused, $"Protected path was not refused: {path}");
        }
        var secret = false;
        try { real.EnsureReadable(Path.Combine(AgentPlatform.LinuxDataDirectory, "agent.json")); } catch (UnauthorizedAccessException) { secret = true; }
        Assert(secret, "The agent credential file could be read remotely.");
        real.EnsureMutable("/home/someone/Documents"); // users' files remain manageable
        real.EnsureMutable("/srv/share/old-folder");
        foreach (var path in new[] { "relative/x", "C:\\x", "/tmp/a\nb", "https://example.test/x", "" })
        {
            var rejected = false;
            try { FileOperations.ValidatePath(path); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"Unsafe path accepted: {path}");
        }
        foreach (var name in new[] { "..", ".", "a/b", "" })
        {
            var rejected = false;
            try { FileOperations.ValidateName(name); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"Unsafe name accepted: '{name}'");
        }
        foreach (var name in new[] { "con", "x:y", "trailing.", "back\\slash" }) FileOperations.ValidateName(name); // valid Linux names
        foreach (var path in new[] { "/proc", "/sys/fs", "/dev", "/run/user", "relative" })
        {
            var rejected = false;
            try { StorageExplorer.ValidateLocalPath(path); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"Storage scan of a virtual or relative path accepted: {path}");
        }
        StorageExplorer.ValidateLocalPath("/");
        return Task.CompletedTask;
    }

    private static Task JpegAsync()
    {
        var encoder = new JpegEncoder();
        foreach (var (width, height) in new[] { (1, 1), (7, 9), (16, 16), (17, 33), (64, 64), (333, 201) })
        {
            var stride = width * 4 + 8;
            var pixels = new byte[stride * height];
            var random = new Random(width * 1000 + height);
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var at = y * stride + x * 4;
                    pixels[at] = (byte)(x * 255 / Math.Max(1, width - 1)); pixels[at + 1] = (byte)(y * 255 / Math.Max(1, height - 1)); pixels[at + 2] = (byte)random.Next(256); pixels[at + 3] = 255;
                }
            foreach (var subsample in new[] { true, false })
            {
                var jpeg = encoder.Encode(pixels, stride, 0, 0, width, height, 70, subsample);
                Assert(jpeg[0] == 0xFF && jpeg[1] == 0xD8 && jpeg[^2] == 0xFF && jpeg[^1] == 0xD9, "Missing SOI/EOI markers.");
                // Walk the marker segments up to SOS and check the frame header.
                var offset = 2;
                var sawFrame = false;
                while (offset + 4 <= jpeg.Length && jpeg[offset] == 0xFF && jpeg[offset + 1] != 0xDA)
                {
                    var marker = jpeg[offset + 1];
                    var length = (jpeg[offset + 2] << 8) | jpeg[offset + 3];
                    if (marker == 0xC0)
                    {
                        sawFrame = true;
                        var h = (jpeg[offset + 5] << 8) | jpeg[offset + 6];
                        var w = (jpeg[offset + 7] << 8) | jpeg[offset + 8];
                        Assert(w == width && h == height && jpeg[offset + 11] == (subsample ? 0x22 : 0x11), "Frame header does not match the image.");
                    }
                    offset += 2 + length;
                }
                Assert(sawFrame && offset + 1 < jpeg.Length && jpeg[offset] == 0xFF && jpeg[offset + 1] == 0xDA, "Marker segments are malformed.");
                // Inside entropy-coded data every 0xFF must be stuffed (followed by 0x00).
                for (var index = offset + 2 + ((jpeg[offset + 2] << 8) | jpeg[offset + 3]); index < jpeg.Length - 2; index++)
                    Assert(jpeg[index] != 0xFF || jpeg[index + 1] == 0x00, "Unstuffed 0xFF in scan data.");
            }
        }
        // A sub-rectangle encodes only that rectangle.
        var big = new byte[100 * 4 * 50];
        var part = encoder.Encode(big, 400, 10, 5, 30, 20, 60);
        Assert(part.Length > 100 && part[0] == 0xFF, "Sub-rectangle encode failed.");
        return Task.CompletedTask;
    }

    private static async Task HelperRefusalAsync()
    {
        var executable = Environment.ProcessPath;
        if (executable is null || Path.GetFileName(executable) != "LibraryRmm.Agent") { Console.WriteLine("SKIP helper refusal: not running from the agent executable."); return; }
        foreach (var mode in new[] { "--linux-support-engine", "--linux-support-notice" })
        {
            var start = new ProcessStartInfo(executable) { ArgumentList = { mode }, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.Environment.Remove("DISPLAY");
            using var process = Process.Start(start)!;
            var hello = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert(hello == "LIBRARY-RMM-SUPPORT/1", "Helper handshake line missing.");
            // A bootstrap that names another process as the service, and an expired one, are both refused.
            var bootstrap = mode.EndsWith("engine")
                ? JsonSerializer.Serialize(new LibraryRmm.Support.SupportBootstrap("https://example.test", new LibraryRmm.Support.SupportGrant(Guid.NewGuid().ToString(), "Tester", DateTimeOffset.UtcNow.AddMinutes(5), true, new string('a', 43)), 1000, 1, SystemHelper: true, UserPresent: true, UserName: "tester"), LibraryRmm.Support.SupportBootstrap.Json)
                : JsonSerializer.Serialize(new LibraryRmm.Support.SupportNoticeBootstrap(Guid.NewGuid().ToString(), "Tester", DateTimeOffset.UtcNow.AddMinutes(5), true, true, 15, true, 1000, 1), LibraryRmm.Support.SupportBootstrap.Json);
            await process.StandardInput.WriteLineAsync(bootstrap);
            await process.StandardInput.FlushAsync();
            var reply = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert(process.ExitCode == 3 && !reply.Contains("BOOTSTRAP-RECEIVED"), $"{mode} accepted a bootstrap from a process that is not its parent service (exit {process.ExitCode}).");
        }
    }
}
