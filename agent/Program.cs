using LibraryRmm.Agent;
using Microsoft.Extensions.Hosting;

// Must run before any other argument check: the relayed program's own arguments are arbitrary
// (they could even contain "--self-test").
if (args.Length >= 1 && args[0] == "--console-relay")
{
    Environment.ExitCode = ConsoleRelay.Run(args[1..]);
    return;
}

if (args.Length == 2 && args[0] == "--self-test-native-progress")
{
    await AgentSelfTests.RunNativeProgressChildAsync(args[1]);
    return;
}

if (args.Length >= 1 && (args[0] == "--self-test-buffered-progress" || args[0].StartsWith("--self-test-relay-", StringComparison.Ordinal)))
{
    Environment.ExitCode = await ConsoleRelayTests.RunChildAsync(args);
    return;
}

if (args.Contains("--self-test-terminal", StringComparer.Ordinal))
{
    await TerminalSelfTests.RunAsync();
    return;
}

if (args.Contains("--self-test", StringComparer.Ordinal))
{
    Environment.ExitCode = await AgentSelfTests.RunAsync();
    return;
}

// Linux remote support helpers: the same executable, started only by the root service with a private
// stdin/stdout channel. "engine" captures/controls the X11 display as root; "notice" runs as the
// signed-in user and shows the approval form and sharing indicator (no network, no capture).
if (args.Length == 1 && args[0] is "--linux-support-engine" or "--linux-support-notice")
{
    Environment.ExitCode = args[0] == "--linux-support-engine" ? LinuxSupportHelpers.RunEngine() : LinuxSupportHelpers.RunNotice();
    return;
}
if (args.Length >= 1 && args[0] == "--write-config" && OperatingSystem.IsLinux())
{
    Environment.ExitCode = LinuxInstallConfig.Run(args[1..]);
    return;
}
if (args.Length >= 1 && args[0] == "--linux-desktop-smoke-test")
{
    Environment.ExitCode = LinuxSupportHelpers.DesktopSmokeTest(args[1..]);
    return;
}

if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
    throw new PlatformNotSupportedException("The endpoint agent supports Windows and Linux.");
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "LibraryRmmAgent");
// No-op unless started by systemd (Type=notify): readiness, stop signals and journald-friendly logs.
builder.Services.AddSystemd();
builder.Services.AddSingleton(AgentConfiguration.Load(args));
builder.Services.AddSingleton<AgentApi>();
builder.Services.AddSingleton<OutputSpool>();
builder.Services.AddSingleton<PowerShellRunner>();
builder.Services.AddSingleton<InventoryCollector>();
builder.Services.AddSingleton<TerminalManager>();
builder.Services.AddHostedService<AgentWorker>();
var host = builder.Build();
if (OperatingSystem.IsLinux())
{
    // systemd's notify socket belongs to this service process only. The notifier caches its path when created, so create
    // it now, then keep the variable away from scripts, terminals and support helpers (systemd rejects their messages).
    _ = host.Services.GetService(typeof(Microsoft.Extensions.Hosting.Systemd.ISystemdNotifier));
    foreach (var name in new[] { "NOTIFY_SOCKET", "WATCHDOG_PID", "WATCHDOG_USEC" }) Environment.SetEnvironmentVariable(name, null);
}
await host.RunAsync();
