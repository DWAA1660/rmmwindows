# Handoff — Linux endpoints (agent 0.2.0)

Status on 2026-12-15: implemented and verified locally on Linux Mint 22 (X11). **Not committed or deployed.** See
`docs/PROGRESS.md` (2026-12-15) for the full verification list and `installer/linux/README.md` for operator
instructions.

## Where things are

| Area | Files |
| --- | --- |
| Platform switch, native helpers | `agent/AgentPlatform.cs` (`AgentPlatform`, `LinuxNative`) |
| Jobs, reboot | `agent/Linux/LinuxScripts.cs`, called from `agent/PowerShellRunner.cs` |
| Terminal | `agent/Linux/LinuxTerminalShell.cs`, `agent/TerminalShell.cs` (`ITerminalShell`), `agent/TerminalManager.cs` |
| Inventory | `agent/Linux/LinuxInventory.cs` (+ `LinuxSessions`), dispatch in `agent/InventoryCollector.cs` |
| Files / storage | `agent/FileOperations.cs`, `agent/StorageExplorer.cs` (Linux policy and mount list) |
| Updates | `agent/AgentUpdater.cs`, `agent/Linux/LinuxUpdater.cs` |
| Remote support | `agent/Linux/LinuxSupportLauncher.cs` (target session, claim, helpers), `LinuxSupportEngine.cs` (relay, consent, capture/input), `LinuxDesktop.cs` (X thread, frame encoder, XTest input), `X11.cs` (P/Invoke), `JpegEncoder.cs`, `LinuxNotice.cs` (GTK notice/indicator, session lock state), `LinuxSupportHelpers.cs` (helper entry points, smoke test) |
| Install config | `agent/Linux/LinuxInstallConfig.cs` (`--write-config`) |
| Self-tests | `agent/Linux/LinuxSelfTests.cs`; `agent/AgentSelfTests.cs` picks Linux/Windows sets |
| Installer | `installer/linux/bootstrap.sh` (`/install.sh`), `install.sh`, `uninstall.sh`, `installer/package-agent.mjs` |
| Server | `server/src/downloads.mjs` (runtimes, `/install.sh`), `app.mjs` (`platform`, update scripts, storage paths), `files.mjs` (POSIX), `netscan.mjs` (`linuxScanScript`), `ai.mjs` |
| Web | `web/src/types.ts` (`platformOf`, `shellName`), `fileExplorerModel.ts`, `FileExplorer.tsx`, `TerminalConsole.tsx`, `components/EnrollmentView.tsx`, `RemoteSupport.tsx` (`noSecureAttention`), `main.tsx` |
| Tests | `server/test/linux.test.mjs`, `web/test/file-explorer.test.mjs` |

## Rules that still apply

- At-most-once: Linux jobs use the same claim/start gate; updates and handoffs never requeue jobs.
- Output: every chunk is kept; terminal and script output are streamed and stored as on Windows.
- Remote support: nothing is captured before consent (or, with the notice disabled, before the indicator is up);
  the indicator stays visible; no staff Stop button on the endpoint; Ctrl+Alt+Shift+F12 works locally; Wayland,
  greeter and root desktops are refused rather than half-supported; Ctrl+Alt+Delete is reported unavailable.

## Before release

1. **Windows canary first.** 0.2.0 changes the target framework to `net10.0` and touches shared code (updater,
   terminal manager, file operations). Run the Windows CI job (`installer/Build-Agent.ps1`, self-tests, companion,
   installer tests, integration test) and install on one Windows computer before enabling automatic updates.
2. Publish the Linux packages with the Docker build (it builds `linux-x64` and `linux-arm64`), set an HTTPS
   `PUBLIC_ORIGIN`, then install one Linux computer from **Add endpoints → Linux**.
3. Try one Fedora or openSUSE computer to exercise dnf/zypper dependency installation, and one Wayland login to see
   the refusal message.

## Known limits / ideas

- X11 only. Wayland would need the xdg-desktop-portal ScreenCast/RemoteDesktop APIs (with their own per-session
  consent dialogs).
- No sign-in-screen or lock-screen support on Linux (by design for now).
- `read -p` prompt text is invisible in the terminal (bash prints it only to a TTY).
- The managed JPEG encoder is about 200 ms for a full 1920×1200 keyframe; patches are much cheaper. libjpeg-turbo
  via P/Invoke would be faster if needed.
- Pending-reboot detection is reliable on Debian/Ubuntu (`/var/run/reboot-required`) and RHEL (`needs-restarting`);
  elsewhere it is reported as unknown.
