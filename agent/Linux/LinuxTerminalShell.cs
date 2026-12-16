using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LibraryRmm.Agent;

/// <summary>
/// One hidden, stateful bash process for a Linux remote terminal. Like the Windows PowerShell terminal, commands are
/// supplied only AFTER durable server start authorization, each command is fenced by a random per-command marker on
/// stdout and stderr, and a private control channel (two inherited anonymous pipes, never a file or socket other users
/// could open) carries readiness and the exit code. bash runs in its own session (setsid); after every command any
/// process still alive in that session is a detached background process, so the terminal ends rather than letting it
/// write into the next command's output. Never recreate this object for the same terminal after failure.
/// </summary>
internal sealed class LinuxTerminalShell : ITerminalShell
{
    private readonly Process process;
    private readonly AnonymousPipeServerStream commands;
    private readonly AnonymousPipeServerStream replies;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private bool ended;
    private volatile bool inputOpen;
    private readonly SemaphoreSlim inputLock = new(1, 1);
    public bool AcceptingInput => inputOpen && !Ended;
    public bool Ended => ended || process.HasExited;

    private LinuxTerminalShell(Process process, AnonymousPipeServerStream commands, AnonymousPipeServerStream replies, StreamReader reader)
    {
        this.process = process; this.commands = commands; this.replies = replies; this.reader = reader;
        writer = new StreamWriter(commands, new UTF8Encoding(false), 8192, true) { AutoFlush = true, NewLine = "\n" };
    }

    public static async Task<LinuxTerminalShell> StartAsync(string directory, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var host = Path.Combine(directory, "terminal-host.sh");
        await File.WriteAllTextAsync(host, Wrapper(directory), new UTF8Encoding(false), ct);
        var commands = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var replies = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var setsid = LinuxNative.FindTool("setsid") ?? throw new IOException("setsid (util-linux) is required for the remote terminal.");
        var start = new ProcessStartInfo(setsid) { StandardInputEncoding = new UTF8Encoding(false) };
        foreach (var argument in new[] { LinuxScripts.Bash, "--noprofile", "--norc", host, commands.GetClientHandleAsString(), replies.GetClientHandleAsString() })
            start.ArgumentList.Add(argument);
        LinuxScripts.Prepare(start, AgentPlatform.IsRoot ? "/root" : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        start.Environment["PS1"] = "";
        var process = new Process { StartInfo = start };
        StreamReader? reader = null;
        try
        {
            if (!process.Start()) throw new IOException("bash did not start.");
            // Only the shell holds the other ends now: its exit closes them, so reads see end-of-file.
            commands.DisposeLocalCopyOfClientHandle();
            replies.DisposeLocalCopyOfClientHandle();
            process.StandardInput.AutoFlush = true;
            process.StandardInput.NewLine = "\n";
            reader = new StreamReader(replies, new UTF8Encoding(false), false, 8192, true);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(20));
            var hello = await LibraryRmm.Support.SupportPipeFraming.ReadLineAsync(reader, 128, startup.Token)
                .WaitAsync(TimeSpan.FromSeconds(20), ct) ?? throw new IOException("The terminal shell exited during startup.");
            // setsid execs bash in place (the child is not a process-group leader), so the shell is the session leader.
            if (hello != "LIBRARY-RMM-TERMINAL/1 " + process.Id.ToString(CultureInfo.InvariantCulture) || LinuxNative.SessionOf(process.Id) != process.Id)
                throw new IOException("Unexpected terminal control handshake.");
            var extra = LinuxNative.ProcessesInSession(process.Id).Where(pid => pid != process.Id).ToArray();
            if (extra.Length > 0) throw new IOException("Unexpected process in a new terminal before any command ran: " + string.Join(", ", extra.Select(LinuxNative.DescribeProcess)));
            return new LinuxTerminalShell(process, commands, replies, reader);
        }
        catch
        {
            reader?.Dispose(); commands.Dispose(); replies.Dispose();
            try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { }
            process.Dispose(); throw;
        }
    }

    public async Task<(ProcessResult Result, string? WorkingDirectory)> ExecuteAsync(string script, Func<string, string, Task> output, int seconds, CancellationToken ct)
    {
        if (Ended) throw new IOException("This terminal process ended. Open a new terminal; state is never recreated automatically.");
        var fence = "__LIBRARY_RMM_" + Guid.NewGuid().ToString("N") + "__";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 3600)));
        // A command that outlives its deadline is ended by killing the shell, which also unblocks every read below.
        using var killOnDeadline = deadline.Token.Register(End);
        var stdout = TerminalShell.ReadUntilFenceAsync(process.StandardOutput.BaseStream, fence, "stdout", output, deadline.Token);
        var stderr = TerminalShell.ReadUntilFenceAsync(process.StandardError.BaseStream, fence, "stderr", output, deadline.Token);
        try
        {
            var source = Convert.ToBase64String(Encoding.UTF8.GetBytes(script.Replace("\r\n", "\n", StringComparison.Ordinal)));
            await writer.WriteLineAsync((fence + " " + source).AsMemory(), deadline.Token);
            var ready = await LibraryRmm.Support.SupportPipeFraming.ReadLineAsync(reader, 16384, deadline.Token);
            using (var message = JsonDocument.Parse(ready ?? throw new IOException("Terminal exited before accepting input.")))
                if (message.RootElement.GetProperty("fence").GetString() != fence || !message.RootElement.GetProperty("ready").GetBoolean())
                    throw new IOException("Terminal input boundary mismatch.");
            inputOpen = true;
            var resultTask = LibraryRmm.Support.SupportPipeFraming.ReadLineAsync(reader, 16384, deadline.Token);
            var pumpFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var pump in new[] { stdout, stderr })
                _ = pump.ContinueWith(t => pumpFault.TrySetException(t.Exception!.InnerExceptions), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (await Task.WhenAny(resultTask, pumpFault.Task) == pumpFault.Task && !resultTask.IsCompleted)
            {
                _ = resultTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                await pumpFault.Task;
            }
            var resultLine = await resultTask;
            inputOpen = false;
            await inputLock.WaitAsync(deadline.Token); inputLock.Release();
            if (resultLine is null) throw new IOException("The shell exited (for example after 'exit') before confirming the command boundary.");
            using var document = JsonDocument.Parse(resultLine);
            var result = document.RootElement;
            if (result.GetProperty("fence").GetString() != fence) throw new IOException("Terminal command boundary mismatch.");
            var exitCode = result.GetProperty("exitCode").GetInt32();
            var cwd = Encoding.UTF8.GetString(Convert.FromBase64String(result.GetProperty("workingDirectory").GetString() ?? ""));
            await Task.WhenAll(stdout, stderr);
            await EnsureNoBackgroundProcessesAsync();
            return (new ProcessResult(exitCode, false, null), cwd);
        }
        catch (Exception exception)
        {
            End();
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* Reported below; accepted chunks remain durable. */ }
            using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (stdout.IsCompletedSuccessfully) try { await TerminalShell.DrainAsync(process.StandardOutput.BaseStream, "stdout", output, drain.Token); } catch (Exception drainFailure) when (drainFailure is OperationCanceledException or IOException) { }
            if (stderr.IsCompletedSuccessfully) try { await TerminalShell.DrainAsync(process.StandardError.BaseStream, "stderr", output, drain.Token); } catch (Exception drainFailure) when (drainFailure is OperationCanceledException or IOException) { }
            var reason = deadline.IsCancellationRequested && !ct.IsCancellationRequested ? "TimeoutException: the command did not finish before its deadline" : exception.GetType().Name + ": " + exception.Message;
            return (new ProcessResult(-1, true, "Terminal ended or timed out; its state will not be recreated and this command will not be retried. " + reason), null);
        }
        finally { inputOpen = false; }
    }

    public async Task WriteInputAsync(string text, CancellationToken ct)
    {
        if (text.Length > 4096 || text.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new InvalidDataException("Invalid terminal reply.");
        await inputLock.WaitAsync(ct);
        try
        {
            if (!AcceptingInput) return;
            await process.StandardInput.WriteLineAsync(text.AsMemory(), ct);
        }
        finally { inputLock.Release(); }
    }

    private async Task EnsureNoBackgroundProcessesAsync()
    {
        int[] extra = [];
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (ended) throw new IOException("Terminal ended while checking for background processes.");
            extra = LinuxNative.ProcessesInSession(process.Id).Where(pid => pid != process.Id).ToArray();
            if (extra.Length == 0) return;
            await Task.Delay(50);
        }
        throw new IOException("A command left background processes running; terminal ended to keep output boundaries reliable: " + string.Join(", ", extra.Select(LinuxNative.DescribeProcess)));
    }

    public void End()
    {
        inputOpen = false; ended = true;
        try
        {
            // Everything started from this terminal shares its session; end all of it, not just bash.
            int pid;
            try { pid = process.Id; } catch (InvalidOperationException) { return; }
            foreach (var member in LinuxNative.ProcessesInSession(pid)) LinuxNative.kill(member, 9);
            if (!process.HasExited) process.Kill(true);
        }
        catch (InvalidOperationException) { }
    }

    public void Dispose() { End(); reader.Dispose(); writer.Dispose(); commands.Dispose(); replies.Dispose(); process.Dispose(); }

    /// <summary>The control loop. Command source arrives base64-encoded after its fence on the private command pipe; the
    /// command runs with the control descriptors closed so programs cannot read or forge boundaries.</summary>
    internal static string Wrapper(string directory) => $$"""
        # Library RMM remote terminal host (generated by the agent). One persistent bash session.
        __rmm_dir='{{directory.Replace("'", "'\\''", StringComparison.Ordinal)}}'
        eval "exec 3<&$1 4>&$2 $1<&- $2>&-"
        set --
        unset HISTFILE
        printf 'LIBRARY-RMM-TERMINAL/1 %s\n' "$$" >&4
        while IFS=' ' read -r __rmm_fence __rmm_source <&3; do
            # Discard replies typed for an earlier command before advertising readiness.
            while IFS= read -r -t 0.02 __rmm_discard; do :; done
            printf '{"fence":"%s","ready":true}\n' "$__rmm_fence" >&4
            printf '%s' "$__rmm_source" | base64 -d > "$__rmm_dir/command.sh"
            __rmm_saved_fence=$__rmm_fence
            . "$__rmm_dir/command.sh" 3<&- 4>&-
            __rmm_code=$?
            printf '%s' "$__rmm_saved_fence"
            printf '%s' "$__rmm_saved_fence" >&2
            printf '{"fence":"%s","exitCode":%d,"workingDirectory":"%s"}\n' "$__rmm_saved_fence" "$__rmm_code" "$(printf '%s' "$PWD" | base64 -w0)" >&4
        done
        """;
}
