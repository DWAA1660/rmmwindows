using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LibraryRmm.Agent;

/// <summary>
/// Read-only Linux inventory with the same JSON shape as the Windows CIM/registry collector, plus "platform".
/// Sources: /etc/os-release, /proc, /sys/class/dmi, statvfs, loginctl and the package database (dpkg, rpm or pacman,
/// plus Flatpak and Snap applications). Nothing is installed or changed.
/// </summary>
internal static class LinuxInventory
{
    /// <summary>Pseudo and image file systems that are not user storage.</summary>
    internal static readonly HashSet<string> VirtualFileSystems = new(StringComparer.Ordinal)
    {
        "proc", "sysfs", "devtmpfs", "devpts", "tmpfs", "securityfs", "cgroup", "cgroup2", "pstore", "bpf", "debugfs", "tracefs", "configfs",
        "fusectl", "mqueue", "hugetlbfs", "autofs", "binfmt_misc", "rpc_pipefs", "nsfs", "efivarfs", "squashfs", "overlay", "ramfs",
        "fuse.gvfsd-fuse", "fuse.portal", "fuse.snapfuse", "nfsd", "selinuxfs", "iso9660", "udf"
    };

    public static async Task<JsonElement> CollectAsync(CancellationToken ct)
    {
        var release = OsRelease();
        var cpu = await CpuPercentAsync(ct);
        var (memoryTotal, memoryAvailable) = Memory();
        var boot = BootTime();
        var adapters = NetworkAdapters();
        var snapshot = new Dictionary<string, object?>
        {
            ["platform"] = "linux",
            ["hostname"] = Environment.MachineName,
            ["osName"] = release.GetValueOrDefault("PRETTY_NAME") ?? release.GetValueOrDefault("NAME") ?? "Linux",
            ["osVersion"] = Limit($"{release.GetValueOrDefault("VERSION_ID") ?? "unknown"} (kernel {Read("/proc/sys/kernel/osrelease") ?? "unknown"})", 200),
            ["architecture"] = RuntimeInformation.OSArchitecture switch { Architecture.X64 => "64-bit (x86_64)", Architecture.Arm64 => "64-bit (aarch64)", var other => other.ToString() },
            ["domain"] = DomainName(),
            ["domainJoined"] = DomainJoined(),
            ["ipv4"] = adapters.SelectMany(adapter => (string[])adapter["ipv4"]!).Distinct().Order(StringComparer.Ordinal).ToArray(),
            ["loggedOnUser"] = LoggedOnUsers(),
            ["bootTime"] = boot?.ToString("o", CultureInfo.InvariantCulture),
            ["cpuPercent"] = cpu,
            ["memoryTotalBytes"] = memoryTotal,
            ["memoryUsedBytes"] = memoryTotal is null || memoryAvailable is null ? null : memoryTotal - memoryAvailable,
            ["agentVersion"] = AgentVersion.Value,
            ["disks"] = Disks(),
            ["software"] = Software(ct),
            ["inventoryCollectedAt"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["uptimeSeconds"] = boot is null ? null : Math.Max(0, Math.Floor((DateTime.UtcNow - boot.Value).TotalSeconds)),
            ["hardware"] = new Dictionary<string, string?>
            {
                ["manufacturer"] = Limit(Read("/sys/class/dmi/id/sys_vendor"), 256),
                ["model"] = Limit(Read("/sys/class/dmi/id/product_name"), 512),
                ["serialNumber"] = Limit(Read("/sys/class/dmi/id/product_serial"), 256),
                ["biosVersion"] = Limit(Read("/sys/class/dmi/id/bios_version"), 512)
            },
            ["networkAdapters"] = adapters,
            ["pendingReboot"] = PendingReboot(out var reasons),
            ["pendingRebootReasons"] = reasons,
            ["directory"] = new { distinguishedName = (string?)null, canonicalName = (string?)null, organizationalUnits = Array.Empty<string>(), domainController = (string?)null, site = (string?)null, error = (string?)null }
        };
        return JsonSerializer.SerializeToElement(snapshot, AgentConfiguration.Json);
    }

    internal static string? Read(string path)
    {
        try { var text = File.ReadAllText(path).Trim(); return text.Length == 0 ? null : text; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
    private static string? Limit(string? text, int maximum) => text is null ? null : text.Length > maximum ? text[..maximum] : text;

    internal static Dictionary<string, string> OsRelease()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in new[] { "/etc/os-release", "/usr/lib/os-release" })
        {
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadLines(path))
            {
                var equals = line.IndexOf('=');
                if (equals <= 0 || line.StartsWith('#')) continue;
                var value = line[(equals + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
                values[line[..equals].Trim()] = value.Replace("\\\"", "\"", StringComparison.Ordinal);
            }
            break;
        }
        return values;
    }

    private static async Task<double?> CpuPercentAsync(CancellationToken ct)
    {
        static (long Idle, long Total)? Sample()
        {
            var line = File.ReadLines("/proc/stat").FirstOrDefault(value => value.StartsWith("cpu ", StringComparison.Ordinal));
            if (line is null) return null;
            var numbers = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(value => long.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            if (numbers.Length < 5) return null;
            // idle + iowait count as idle time; guest time is already included in user/nice.
            return (numbers[3] + numbers[4], numbers.Take(8).Sum());
        }
        try
        {
            var first = Sample();
            await Task.Delay(500, ct);
            var second = Sample();
            if (first is null || second is null || second.Value.Total <= first.Value.Total) return null;
            var busy = 1 - (double)(second.Value.Idle - first.Value.Idle) / (second.Value.Total - first.Value.Total);
            return Math.Round(Math.Clamp(busy * 100, 0, 100), 1);
        }
        catch (Exception exception) when (exception is IOException or FormatException) { return null; }
    }

    private static (long? Total, long? Available) Memory()
    {
        long? total = null, available = null;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !long.TryParse(parts[1], CultureInfo.InvariantCulture, out var kib)) continue;
                if (parts[0] == "MemTotal:") total = kib * 1024;
                else if (parts[0] == "MemAvailable:") available = kib * 1024;
            }
        }
        catch (IOException) { }
        return (total, available);
    }

    internal static DateTime? BootTime()
    {
        try
        {
            var line = File.ReadLines("/proc/stat").FirstOrDefault(value => value.StartsWith("btime ", StringComparison.Ordinal));
            return line is not null && long.TryParse(line[6..].Trim(), CultureInfo.InvariantCulture, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
        }
        catch (IOException) { return null; }
    }

    private static string DomainName()
    {
        try { return IPGlobalProperties.GetIPGlobalProperties().DomainName ?? ""; }
        catch (NetworkInformationException) { return ""; }
    }

    /// <summary>True when realmd/SSSD or Samba winbind reports domain membership; null when that cannot be determined.</summary>
    private static bool? DomainJoined()
    {
        try
        {
            if (LinuxNative.FindTool("realm") is { } realm)
            {
                var (code, output) = LinuxNative.RunTool(realm, ["list", "--name-only"], 5000);
                if (code == 0) return output.Trim().Length > 0;
            }
            return File.Exists("/etc/sssd/sssd.conf") ? true : false;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>Users with an active graphical or console session (systemd-logind), active seat first.</summary>
    internal static string LoggedOnUsers()
    {
        try
        {
            var sessions = LinuxSessions.List();
            return string.Join(", ", sessions.Where(session => session.Class == "user" && session.Name.Length > 0)
                .OrderByDescending(session => session.Active).ThenBy(session => session.Remote)
                .Select(session => session.Name).Distinct(StringComparer.Ordinal).Take(20));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception or InvalidDataException) { return ""; }
    }

    internal static List<Dictionary<string, object?>> Disks()
    {
        var disks = new List<Dictionary<string, object?>>();
        var devices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in Mounts())
        {
            if (!mount.Device.StartsWith("/dev/", StringComparison.Ordinal) || mount.Device.StartsWith("/dev/loop", StringComparison.Ordinal) || VirtualFileSystems.Contains(mount.Type)) continue;
            if (!devices.Add(mount.Device)) continue; // Bind mounts and btrfs subvolumes repeat a device.
            try
            {
                var drive = new DriveInfo(mount.MountPoint);
                disks.Add(new() { ["name"] = mount.MountPoint, ["label"] = $"{mount.Device} ({mount.Type})", ["totalBytes"] = drive.TotalSize, ["freeBytes"] = drive.AvailableFreeSpace });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
            if (disks.Count >= 128) break;
        }
        return disks;
    }

    internal sealed record MountEntry(string Device, string MountPoint, string Type);
    internal static IEnumerable<MountEntry> Mounts()
    {
        string[] lines;
        try { lines = File.ReadAllLines("/proc/self/mounts"); } catch (IOException) { yield break; }
        foreach (var line in lines)
        {
            var parts = line.Split(' ');
            if (parts.Length < 3) continue;
            // /proc/mounts escapes spaces, tabs, newlines and backslashes as octal.
            yield return new MountEntry(Unescape(parts[0]), Unescape(parts[1]), parts[2]);
        }
    }
    private static string Unescape(string value) => value.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");

    private static List<Dictionary<string, string>> Software(CancellationToken ct)
    {
        var items = new List<Dictionary<string, string>>();
        void Add(string name, string version, string publisher, string date)
        {
            if (name.Length == 0 || items.Count >= 29000) return;
            items.Add(new() { ["name"] = Limit(name, 1000)!, ["version"] = Limit(version, 300)!, ["publisher"] = Limit(publisher, 1000)!, ["installDate"] = Limit(date, 100)! });
        }
        IEnumerable<string[]> Rows(string tool, string[] arguments)
        {
            if (LinuxNative.FindTool(tool) is not { } path) return [];
            try
            {
                var (code, output) = LinuxNative.RunTool(path, arguments, 60000);
                return code == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')) : [];
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception) { return []; }
        }
        ct.ThrowIfCancellationRequested();
        foreach (var row in Rows("dpkg-query", ["-W", "-f=${db:Status-Abbrev}\t${binary:Package}\t${Version}\t${Maintainer}\n"]))
            if (row.Length >= 4 && row[0].StartsWith("ii", StringComparison.Ordinal)) Add(row[1], row[2], row[3], "");
        if (items.Count == 0)
            foreach (var row in Rows("rpm", ["-qa", "--qf", "%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\t%{INSTALLTIME:date}\n"]))
                if (row.Length >= 4) Add(row[0], row[1], row[2] == "(none)" ? "" : row[2], row[3]);
        if (items.Count == 0)
            foreach (var row in Rows("pacman", ["-Q"]))
                if (row.Length >= 1 && row[0].Split(' ') is [var name, var version]) Add(name, version, "", "");
        ct.ThrowIfCancellationRequested();
        foreach (var row in Rows("flatpak", ["list", "--app", "--columns=name,version,origin"]))
            if (row.Length >= 3) Add(row[0] + " (Flatpak)", row[1], row[2], "");
        foreach (var line in Rows("snap", ["list"]).Skip(1))
            if (line.Length >= 1 && line[0].Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 5 } columns) Add(columns[0] + " (Snap)", columns[1], columns[4], "");
        return items.DistinctBy(item => (item["name"], item["version"])).OrderBy(item => item["name"], StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<Dictionary<string, object?>> NetworkAdapters()
    {
        var adapters = new List<Dictionary<string, object?>>();
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); } catch (NetworkInformationException) { return adapters; }
        foreach (var adapter in interfaces.Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback).Take(128))
        {
            try
            {
                var properties = adapter.GetIPProperties();
                var mac = adapter.GetPhysicalAddress().ToString();
                adapters.Add(new()
                {
                    ["name"] = Limit(adapter.Name, 512),
                    ["mac"] = mac.Length == 0 ? null : string.Join(':', Enumerable.Range(0, mac.Length / 2).Select(index => mac.Substring(index * 2, 2))),
                    ["ipv4"] = properties.UnicastAddresses.Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork).Select(address => address.Address.ToString()).Take(128).ToArray(),
                    ["gateways"] = properties.GatewayAddresses.Select(address => address.Address.ToString()).Take(128).ToArray(),
                    ["dnsServers"] = DnsServers(properties),
                    ["dhcpEnabled"] = null
                });
            }
            catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException) { }
        }
        return adapters;
    }
    private static string[] DnsServers(IPInterfaceProperties properties)
    {
        try { return properties.DnsAddresses.Select(address => address.ToString()).Take(128).ToArray(); }
        catch (PlatformNotSupportedException) { return []; }
    }

    /// <summary>Debian/Ubuntu signal a needed restart with /run/reboot-required (packages in reboot-required.pkgs).
    /// Other distributions: dnf's needs-restarting -r when present; otherwise unknown (null).</summary>
    internal static bool? PendingReboot(out string[] reasons)
    {
        var list = new List<string>();
        if (File.Exists("/run/reboot-required") || File.Exists("/var/run/reboot-required"))
        {
            var packages = Read("/run/reboot-required.pkgs") ?? Read("/var/run/reboot-required.pkgs");
            list.Add(packages is null ? "System updates require a reboot" :
                "System updates require a reboot: " + Limit(string.Join(", ", packages.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct().Take(20)), 400));
            reasons = list.ToArray();
            return true;
        }
        if (LinuxNative.FindTool("needs-restarting") is { } tool)
        {
            try
            {
                var (code, _) = LinuxNative.RunTool(tool, ["-r"], 20000);
                if (code == 1) { reasons = ["System updates require a reboot (needs-restarting)"]; return true; }
                if (code == 0) { reasons = []; return false; }
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
        }
        reasons = [];
        return File.Exists("/usr/lib/update-notifier/update-motd-reboot-required") || LinuxNative.FindTool("dpkg") is not null ? false : null;
    }
}

/// <summary>systemd-logind sessions, read with loginctl (no D-Bus binding needed).</summary>
internal static class LinuxSessions
{
    internal sealed record Session(string Id, string Name, uint Uid, string Type, string Class, string Display, string Seat, bool Active, bool Remote, string State, int Leader, bool Locked);

    public static List<Session> List()
    {
        var loginctl = LinuxNative.FindTool("loginctl") ?? throw new IOException("loginctl is not available (systemd-logind is required).");
        var (code, output) = LinuxNative.RunTool(loginctl, ["list-sessions", "--no-legend", "--no-pager"], 5000);
        if (code != 0) throw new IOException("loginctl could not list sessions.");
        var sessions = new List<Session>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(64))
        {
            var id = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (id is null || id.Length > 32 || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) continue;
            var (showCode, show) = LinuxNative.RunTool(loginctl, ["show-session", id, "--no-pager", "-p", "Id", "-p", "Name", "-p", "User", "-p", "Type", "-p", "Class",
                "-p", "Display", "-p", "Seat", "-p", "Active", "-p", "Remote", "-p", "State", "-p", "Leader", "-p", "LockedHint"], 5000);
            if (showCode != 0) continue;
            var values = show.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(item => item.Split('=', 2)).Where(item => item.Length == 2)
                .GroupBy(item => item[0]).ToDictionary(group => group.Key, group => group.First()[1].Trim(), StringComparer.Ordinal);
            string Value(string key) => values.GetValueOrDefault(key, "");
            sessions.Add(new Session(id, Value("Name"), uint.TryParse(Value("User"), CultureInfo.InvariantCulture, out var uid) ? uid : uint.MaxValue, Value("Type"), Value("Class"),
                Value("Display"), Value("Seat"), Value("Active") == "yes", Value("Remote") == "yes", Value("State"),
                int.TryParse(Value("Leader"), CultureInfo.InvariantCulture, out var leader) ? leader : 0, Value("LockedHint") == "yes"));
        }
        return sessions;
    }
}
