using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LibraryRmm.Agent;

/// <summary>
/// Linux script jobs. The "powershell" job kind is the console's generic script job: on Linux it runs the script with
/// bash, or with the interpreter named on its first "#!" line (python3, pwsh, ...). Each job is a fresh, noninteractive
/// root process with stdin closed; output, timeout and at-most-once handling are shared with Windows.
/// </summary>
internal static class LinuxScripts
{
    public const string Bash = "/bin/bash";

    public static Task<ProcessResult> RunScriptAsync(string script, string workingDirectory, Func<string, string, Task> onOutput, int timeoutSeconds, CancellationToken ct)
    {
        Directory.CreateDirectory(workingDirectory);
        var scriptPath = Path.Combine(workingDirectory, "command.sh");
        // Windows line endings would make bash see "\r" as part of every command.
        File.WriteAllText(scriptPath, script.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ProcessStartInfo start;
        if (script.StartsWith("#!", StringComparison.Ordinal)) start = new ProcessStartInfo(scriptPath);
        else
        {
            start = new ProcessStartInfo(Bash);
            foreach (var argument in new[] { "--noprofile", "--norc", scriptPath }) start.ArgumentList.Add(argument);
        }
        Prepare(start, workingDirectory);
        return PowerShellRunner.RunProcessAsync(start, onOutput, timeoutSeconds, ct);
    }

    /// <summary>Common environment for agent-started shells: UTF-8, no pagers or interactive package prompts.</summary>
    public static void Prepare(ProcessStartInfo start, string workingDirectory)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true; start.RedirectStandardError = true; start.RedirectStandardInput = true;
        start.StandardOutputEncoding = new UTF8Encoding(false); start.StandardErrorEncoding = new UTF8Encoding(false);
        start.WorkingDirectory = workingDirectory;
        var environment = start.Environment;
        environment["LANG"] = "C.UTF-8";
        environment["LC_ALL"] = "C.UTF-8";
        environment["TERM"] = "dumb";
        environment["PAGER"] = "cat";
        environment["SYSTEMD_PAGER"] = "";
        environment["GIT_PAGER"] = "cat";
        environment["DEBIAN_FRONTEND"] = "noninteractive";
        environment["COLUMNS"] = "32767";
        if (!environment.ContainsKey("HOME") || string.IsNullOrEmpty(environment["HOME"])) environment["HOME"] = AgentPlatform.IsRoot ? "/root" : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!environment.ContainsKey("PATH") || string.IsNullOrEmpty(environment["PATH"])) environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        // The agent's own credentials and configuration are never passed to scripts.
        foreach (var key in environment.Keys.Where(key => key.StartsWith("LIBRARY_RMM", StringComparison.Ordinal)).ToArray()) environment.Remove(key);
    }

    /// <summary>
    /// Schedules one reboot with a systemd timer (precise to the second), falling back to shutdown -r +minutes.
    /// The job confirms only that the request was accepted; it is never repeated automatically.
    /// </summary>
    public static async Task<ProcessResult> ScheduleRebootAsync(int delaySeconds, string reason, Func<string, string, Task> onOutput, CancellationToken ct)
    {
        var systemdRun = LinuxNative.FindTool("systemd-run");
        var systemctl = LinuxNative.FindTool("systemctl");
        ProcessStartInfo start;
        if (systemdRun is not null && systemctl is not null && Directory.Exists("/run/systemd/system"))
        {
            var unit = "library-rmm-reboot-" + Guid.NewGuid().ToString("N")[..12];
            start = new ProcessStartInfo(systemdRun);
            foreach (var argument in new[] { "--unit=" + unit, "--description=Library RMM scheduled reboot: " + Clean(reason), "--on-active=" + delaySeconds.ToString(CultureInfo.InvariantCulture) + "s",
                "--timer-property=AccuracySec=1s", systemctl, "reboot" })
                start.ArgumentList.Add(argument);
            await onOutput("system", $"Scheduling reboot with systemd timer {unit}.timer in {delaySeconds} seconds. Cancel locally with: systemctl stop {unit}.timer\n");
        }
        else
        {
            var shutdown = LinuxNative.FindTool("shutdown") ?? throw new InvalidOperationException("Neither systemd-run nor shutdown is available to schedule a reboot.");
            var minutes = Math.Max(1, (int)Math.Ceiling(delaySeconds / 60d));
            start = new ProcessStartInfo(shutdown);
            foreach (var argument in new[] { "-r", "+" + minutes.ToString(CultureInfo.InvariantCulture), Clean(reason) }) start.ArgumentList.Add(argument);
            await onOutput("system", $"Scheduling reboot with shutdown -r in {minutes} minute(s) (shutdown counts whole minutes).\n");
        }
        Prepare(start, "/");
        var result = await PowerShellRunner.RunProcessAsync(start, onOutput, 15, ct);
        if (result.ExitCode == 0 && !result.Interrupted && LinuxNative.FindTool("wall") is { } wall)
        {
            // Courtesy notice to signed-in terminals; failure does not affect the scheduled reboot.
            try { LinuxNative.RunTool(wall, [$"Library IT: this computer will restart in about {delaySeconds} seconds. {Clean(reason)}"], 5000); }
            catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
        }
        return result;
    }

    private static string Clean(string text) => new(text.Where(character => !char.IsControl(character)).Take(200).ToArray());
}
