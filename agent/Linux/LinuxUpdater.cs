using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LibraryRmm.Agent;

/// <summary>
/// Linux half of the startup self-update. Same safety rules as Windows: only a strictly newer, verified package from the
/// enrolled origin; the archive SHA-256 and inner manifest/executable hash are checked before handover. The package is
/// a .tar.gz; extraction refuses links, devices, absolute or "..". A transient systemd unit (outside this service's
/// cgroup, so stopping the service cannot kill it) runs the package's own install.sh, which preserves enrollment,
/// restarts only library-rmm-agent and never reboots. If installation fails, the helper starts the existing service.
/// </summary>
internal static class LinuxUpdater
{
    internal static string DownloadPath => $"/downloads/library-rmm-agent-{AgentPlatform.Runtime}.tar.gz";
    internal const string ExecutableName = "LibraryRmm.Agent";

    /// <summary>The install directory when this process is the installed service binary (/opt/library-rmm/LibraryRmm.Agent).</summary>
    internal static string? InstalledDirectory()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path) || Path.GetFileName(path) != ExecutableName) return null;
        var directory = Path.GetDirectoryName(path);
        return directory == AgentPlatform.LinuxInstallDirectory ? directory : null;
    }

    internal static void ExtractVerified(string archive, string destination, string expectedVersion, long maximumBytes)
    {
        if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
        var root = Path.GetFullPath(destination).TrimEnd('/') + "/";
        Directory.CreateDirectory(root);
        long extracted = 0;
        using (var file = File.OpenRead(archive))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            TarEntry? entry;
            var count = 0;
            while ((entry = tar.GetNextEntry()) is not null)
            {
                if (++count > 10000) throw new InvalidDataException("Agent package holds too many entries.");
                var name = entry.Name.Replace('\\', '/');
                while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                if (name.Length == 0 || name == ".") continue;
                if (name.StartsWith('/') || name.Split('/').Contains("..")) throw new InvalidDataException("Agent package contains an unsafe path.");
                var target = Path.GetFullPath(Path.Combine(root, name));
                if (!target.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("Agent package contains an unsafe path.");
                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(target);
                        break;
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                        extracted += entry.Length;
                        if (extracted > maximumBytes) throw new InvalidDataException("Agent package expands beyond supported bounds.");
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        if (File.Exists(target)) throw new InvalidDataException("Agent package repeats a file.");
                        entry.ExtractToFile(target, overwrite: false);
                        // Only owner write; executables keep their execute bits, nothing is setuid/setgid.
                        File.SetUnixFileMode(target, (entry.Mode & UnixFileMode.UserExecute) != 0
                            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                        break;
                    case TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes:
                        break;
                    default:
                        throw new InvalidDataException("Agent package contains a link or special file.");
                }
            }
        }
        var top = Directory.GetDirectories(root);
        // Packages contain one top-level folder; use it as the package root.
        var package = top.Length == 1 && !File.Exists(Path.Combine(root, "package-manifest.json")) ? top[0] : root.TrimEnd('/');
        var manifestPath = Path.Combine(package, "package-manifest.json");
        var installer = Path.Combine(package, "install.sh");
        var executable = Path.Combine(package, "agent", ExecutableName);
        if (!File.Exists(manifestPath) || !File.Exists(installer) || !File.Exists(executable))
            throw new InvalidDataException("Agent package is missing its manifest, installer or executable.");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var inner = document.RootElement;
        if (!inner.TryGetProperty("version", out var version) || version.GetString() != expectedVersion ||
            !inner.TryGetProperty("runtime", out var runtime) || runtime.GetString() != AgentPlatform.Runtime ||
            !inner.TryGetProperty("agentSha256", out var agentHash) || agentHash.GetString() is not { } expectedAgentHash)
            throw new InvalidDataException("Inner package manifest does not match the advertised version.");
        using var stream = File.OpenRead(executable);
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != expectedAgentHash.ToLowerInvariant())
            throw new InvalidDataException("Agent executable hash does not match the package manifest.");
        if (package != root.TrimEnd('/'))
        {
            // Flatten so the staged directory itself is the package root, as the Windows staging is.
            foreach (var item in Directory.GetFileSystemEntries(package)) Directory.Move(item, Path.Combine(root, Path.GetFileName(item)));
            Directory.Delete(package);
        }
    }

    internal static string BuildHelperScript(StagedUpdate staged, string installDirectory, AgentConfiguration configuration)
    {
        static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var updates = Path.Combine(configuration.DataDirectory, "updates");
        var origin = new Uri(configuration.ServerUrl).GetLeftPart(UriPartial.Authority);
        var log = Path.Combine(updates, $"update-{staged.Version}.log");
        var insecure = configuration.AllowInsecureLocalhost ? " --allow-insecure-localhost" : "";
        return $$"""
            #!/bin/bash
            # Generated by the Library RMM agent. Applies a verified package, then exits.
            result={{Quote(Path.Combine(updates, "update-result.json"))}}
            log={{Quote(log)}}
            code=1
            error=install_failed
            if /bin/bash {{Quote(Path.Combine(staged.Directory, "install.sh"))}} --update --server-url {{Quote(origin)}} --install-dir {{Quote(installDirectory)}} --data-dir {{Quote(configuration.DataDirectory)}} --package-dir {{Quote(staged.Directory)}}{{insecure}} >>"$log" 2>&1; then
                code=0; error=null; echo 'Agent update to {{staged.Version}} completed.' >>"$log"
            else
                echo 'Agent update failed: install_failed' >>"$log"
                systemctl start {{AgentPlatform.LinuxServiceName}}.service >/dev/null 2>&1 || true
            fi
            if [ "$error" = null ]; then error_json=null; stage=complete; success=true; else error_json="\"$error\""; stage=install; success=false; fi
            tmp="$result.$$.tmp"
            printf '{"schemaVersion":1,"version":"{{staged.Version}}","success":%s,"errorCode":%s,"stage":"%s","completedAt":"%s"}' "$success" "$error_json" "$stage" "$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)" >"$tmp" && mv -f "$tmp" "$result"
            exit $code
            """;
    }

    internal static void Launch(StagedUpdate staged, string installDirectory, AgentConfiguration configuration)
    {
        var helper = Path.Combine(staged.Directory, "apply-update.sh");
        File.WriteAllText(helper, BuildHelperScript(staged, installDirectory, configuration), new UTF8Encoding(false));
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var systemdRun = LinuxNative.FindTool("systemd-run") ?? throw new InvalidOperationException("systemd-run is required to apply agent updates.");
        var start = new ProcessStartInfo(systemdRun) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        // A transient unit is outside the agent service's control group, so stopping the service does not end it.
        foreach (var argument in new[] { "--unit=library-rmm-update-" + Guid.NewGuid().ToString("N")[..12], "--collect", "--quiet",
            "--description=Library RMM agent update " + staged.Version, "--property=TimeoutStartSec=30min", LinuxScripts.Bash, helper })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Update helper did not start.");
        if (!process.WaitForExit(15000) || process.ExitCode != 0) throw new InvalidOperationException("systemd did not accept the update helper unit.");
    }
}
