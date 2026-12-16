# Park County Library RMM

Self-hosted Windows and Linux endpoint management with a Linux web console, a service agent for Windows (LocalSystem service) and Linux (root systemd service), durable full command output, script library, schedules, inventory, storage inspection and bulk actions.

Target: **https://rmm.parkcountylibrary.org** · [Private source repository](https://github.com/DWAA1660/rmmwindows)

## Install an endpoint

The console's **Add endpoints** page shows these commands with your server's address. New computers appear under
**Add endpoints → Waiting for approval**; approve them there (or use an optional enrollment token to skip approval).
Installers verify the package checksum, never reboot, and re-running one updates the agent and keeps its identity.

### Windows — by hand

Open **Windows PowerShell as administrator** and run:

```powershell
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$installer = Join-Path $env:TEMP 'Install-LibraryRmm.ps1'
Invoke-WebRequest -UseBasicParsing 'https://rmm.parkcountylibrary.org/install.ps1' -OutFile $installer
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installer
if ($LASTEXITCODE -ne 0) { throw "Library RMM install failed with exit code $LASTEXITCODE" }
```

### Windows — Action1

Paste the same block into an Action1 PowerShell **Run script** action. It runs unattended as SYSTEM with no token or
prompts and reports failures to Action1. Details: [`installer/README.md`](installer/README.md).

### Linux — by hand

Ubuntu, Linux Mint, Debian, Fedora/RHEL, openSUSE or Arch, x64 or ARM64. In a terminal:

```bash
curl -fsSL --proto '=https' 'https://rmm.parkcountylibrary.org/install.sh' -o /tmp/library-rmm-install.sh && sudo bash /tmp/library-rmm-install.sh
```

The agent is self-contained (no .NET needed). Missing system libraries are installed automatically with apt, dnf,
zypper or pacman, and the agent runs as the `library-rmm-agent` systemd service.

### Linux — Action1 (no sudo password)

Action1 runs Linux scripts as root, so no password is needed. Create a Bash script in Action1's **Script Library**
and run it on your Linux endpoints:

```bash
set -euo pipefail
installer=$(mktemp /tmp/library-rmm-install.XXXXXXXX)
trap 'rm -f "$installer"' EXIT
curl -fsSL --proto '=https' --max-time 300 -o "$installer" 'https://rmm.parkcountylibrary.org/install.sh'
bash "$installer"
```

To skip approval, end with `LIBRARY_RMM_ENROLLMENT_TOKEN='<token>' bash "$installer"` using a use-limited,
short-lived token. Details, options, remote-support requirements (X11 desktop sessions) and uninstall:
[`installer/linux/README.md`](installer/linux/README.md).

Packages are hosted directly on the website; no GitHub login is required on endpoints.

## Workspaces

- `server/` — authenticated Node 24+ / Express API and SQLite durable state.
- `web/` — React / TypeScript console.
- `agent/` — .NET 10 agent: Windows service and Linux systemd service (`agent/Linux/`), outbound HTTPS only.
- `installer/` — Windows installer, uninstall and package scripts; `installer/linux/` for Linux.
- `deploy/` — isolated Docker Compose, Nginx vhost, scoped GitHub updater.
- `docs/` — architecture, API, deployment instructions, progress and contributor handoffs.

## Develop

Requires Node 24+, .NET 10 SDK for agent builds. In separate terminals:

```powershell
cd server
npm ci
$env:ADMIN_USERNAME = 'admin'
$env:ADMIN_PASSWORD = '<choose a strong development password>'
$env:PUBLIC_ORIGIN = 'http://localhost:5173'
$env:COOKIE_SECURE = 'false'
npm start
```

```powershell
cd web
npm ci
npm run dev
```

Never use development credentials in production. See `docs/DEPLOYMENT.md` for Linux setup and `docs/PROGRESS.md` for actual verification/deployment status.

## Two critical guarantees

**At-most-once commands:** the server consumes jobs before execution and never automatically reissues them. Reboot Restore or a rollback of the endpoint cannot reset the server ledger. An interrupted/ambiguous operation requires an explicit new operator request. This trades automatic retry for avoiding duplicate disruptive actions. Restoring the server database to an older snapshot can restore old queued jobs; do not restore and reconnect endpoints without reconciliation.

**Complete emitted output:** sequenced stdout/stderr chunks are durably stored, retrieved with pagination, and downloadable in full. The application does not silently cut off long results. Scripts run as PowerShell on Windows and bash on Linux. PowerShell commands can apply their own formatting limits; prefer `Format-List`, `ConvertTo-Json -Depth ...` or explicit widths when needed.

## Remote assistance

Browser remote support with a persistent on-screen sharing indicator, an administrator-controlled approval notice and a local Ctrl+Alt+Shift+F12 emergency stop. Windows uses the interactive companion; Linux supports signed-in X11 desktops (Wayland and the sign-in screen are refused). No covert capture.

## Collaboration

Read `AGENTS.md` and the docs before contributing. Keep handoffs accurate, never commit secrets, and preserve replay prevention when changing the agent or job API.
