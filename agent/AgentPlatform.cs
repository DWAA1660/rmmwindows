using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace LibraryRmm.Agent;

/// <summary>Facts about the operating system the agent runs on, and the fixed Linux install locations.</summary>
public static class AgentPlatform
{
    public static bool IsLinux => OperatingSystem.IsLinux();
    public static bool IsWindows => OperatingSystem.IsWindows();
    /// <summary>"windows" or "linux"; reported in inventory so the console can choose scripts, paths and labels.</summary>
    public static string Name => IsLinux ? "linux" : "windows";
    /// <summary>Package runtime this build installs and updates from.</summary>
    public static string Runtime => IsLinux ? (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64") : "win-x64";

    public const string LinuxInstallDirectory = "/opt/library-rmm";
    public const string LinuxDataDirectory = "/var/lib/library-rmm";
    public const string LinuxServiceName = "library-rmm-agent";

    /// <summary>Running as the installed service (Windows SCM or systemd), not a console/test run.</summary>
    public static bool IsService => IsLinux ? SystemdHelpers.IsSystemdService() : WindowsServiceHelpers.IsWindowsService();

    public static bool IsRoot => IsLinux && LinuxNative.geteuid() == 0;

    /// <summary>Case rules of the local file system as the agent treats them.</summary>
    public static StringComparison PathComparison => IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    public static StringComparer PathComparer => IsLinux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}

/// <summary>The few libc calls the Linux agent needs. Never called on Windows.</summary>
internal static partial class LinuxNative
{
    [DllImport("libc", SetLastError = true)] public static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] public static extern int getpid();
    [DllImport("libc", SetLastError = true, EntryPoint = "realpath")] private static extern IntPtr RealPathNative(byte[] path, IntPtr resolved);
    [DllImport("libc")] private static extern void free(IntPtr pointer);
    [DllImport("libc", SetLastError = true)] public static extern int kill(int pid, int signal);

    /// <summary>Every symbolic link in every component resolved (realpath(3)). Throws for missing paths.</summary>
    public static string RealPath(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        var result = RealPathNative(bytes, IntPtr.Zero);
        if (result == IntPtr.Zero) throw new IOException($"{path} could not be resolved to its real location (errno {Marshal.GetLastPInvokeError()}).");
        try { return Marshal.PtrToStringUTF8(result) ?? throw new IOException($"{path} could not be resolved."); }
        finally { free(result); }
    }

    /// <summary>The session ID (field 6 of /proc/PID/stat) of a process, or -1 when it is gone.</summary>
    public static int SessionOf(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            // The command name (field 2) is in parentheses and may contain spaces or ')'.
            var close = stat.LastIndexOf(')');
            var fields = stat[(close + 2)..].Split(' ');
            // fields[0]=state, [1]=ppid, [2]=pgrp, [3]=session
            return int.Parse(fields[3], System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return -1; }
    }

    /// <summary>Live processes (not zombies) whose session ID is <paramref name="session"/>.</summary>
    public static int[] ProcessesInSession(int session)
    {
        var result = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var close = stat.LastIndexOf(')');
                var fields = stat[(close + 2)..].Split(' ');
                if (fields[0] == "Z" || fields[0] == "X") continue;
                if (int.Parse(fields[3], System.Globalization.CultureInfo.InvariantCulture) == session) result.Add(pid);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { }
        }
        return result.ToArray();
    }

    public static string DescribeProcess(int pid)
    {
        try { return pid + ":" + File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return pid + ":exited_or_unavailable"; }
    }

    /// <summary>Runs a fixed system tool and returns its stdout (bounded); never through a shell.</summary>
    public static (int ExitCode, string Output) RunTool(string file, IEnumerable<string> arguments, int timeoutMs = 10000, IDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";
        if (environment is not null) foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new IOException($"{file} did not start.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish within {timeoutMs / 1000} seconds.");
        }
        process.WaitForExit();
        _ = errors.Result;
        var text = output.Result;
        return (process.ExitCode, text.Length > 32 * 1024 * 1024 ? text[..(32 * 1024 * 1024)] : text);
    }

    /// <summary>First existing executable among fixed system locations (never PATH lookups from the environment).</summary>
    public static string? FindTool(string name)
    {
        foreach (var directory in new[] { "/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/local/bin" })
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
