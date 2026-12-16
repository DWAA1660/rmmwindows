# Linux agent installer

The Linux agent is the same program as the Windows agent, published **self-contained** for `linux-x64` and
`linux-arm64`. Endpoints do **not** need .NET installed. It runs as the root systemd service `library-rmm-agent` and
connects outbound over HTTPS only.

Supported: systemd distributions on x64 or ARM64 — Ubuntu 22.04+, Linux Mint 21+, Debian 12+, Fedora 39+,
RHEL/Rocky/Alma 9+, openSUSE Leap 15.5+/Tumbleweed and Arch. Tested live on Linux Mint 22 (x64, X11/Cinnamon).

## Install from the RMM website (recommended)

In the console open **Add endpoints → Install the agent → Linux**, copy the command and run it in a terminal on the
Linux computer:

```bash
curl -fsSL --proto '=https' 'https://rmm.parkcountylibrary.org/install.sh' -o /tmp/library-rmm-install.sh && sudo bash /tmp/library-rmm-install.sh
```

No `curl`? Use `wget -q --https-only -O /tmp/library-rmm-install.sh https://rmm.parkcountylibrary.org/install.sh`.

What it does:

1. Picks the x64 or ARM64 package and reads its SHA-256 from `/api/agent-download?runtime=…`.
2. Downloads the `.tar.gz`, verifies the SHA-256 and refuses links, devices, absolute paths or `..` in the archive.
3. Runs the package's `install.sh`, which:
   - installs **missing system packages** with the distribution's package manager (apt, dnf, yum, zypper or
     pacman): OpenSSL, libstdc++, CA certificates, `util-linux` (setpriv), `iproute2`, `iputils`, `python3` (network
     scans) and — on computers with a graphical desktop — the X11/XTest/XRandR/XFixes and GTK 3 libraries used by
     remote support. Nothing already present is reinstalled. One broken third-party apt source only produces a
     warning;
   - copies the agent to `/opt/library-rmm` (root-owned, 0755) and keeps its data in `/var/lib/library-rmm` (0700);
   - creates the computer's join request (or enrolls with a token, below) in `agent.json` (0600). An existing
     enrollment for the same server is kept; a different server is refused;
   - writes and starts `/etc/systemd/system/library-rmm-agent.service` (`Type=notify`, restarts on failure).
4. The computer appears under **Add endpoints → Waiting for approval**. Approve it there.

The computer is never rebooted. Re-running the command updates the agent and keeps its identity.

### Unattended rollout with an enrollment token

Create a token under **Add endpoints → Enrollment tokens**, put it in a root-only file and pass the file (tokens are
never put on a command line or in a URL):

```bash
sudo install -m 600 /dev/null /root/rmm-token && sudo nano /root/rmm-token
```

```bash
sudo bash /tmp/library-rmm-install.sh --enrollment-token-file /root/rmm-token && sudo rm -f /root/rmm-token
```

`--prompt-for-token` asks for the token interactively instead. The variable `LIBRARY_RMM_ENROLLMENT_TOKEN` also works
when it is passed into the root environment.

### Options

| Option | Meaning |
| --- | --- |
| `--download-only` | Download and verify only; nothing is installed (no sudo needed). |
| `--enrollment-token-file F` / `--prompt-for-token` | Enroll with a token instead of console approval. |
| `--no-dependencies` | Do not install missing system packages (they are listed as a warning). |
| `--desktop-libraries yes\|no` | Force installing or skipping the X11/GTK libraries (default: only on graphical computers). |
| `--poll-seconds N`, `--inventory-minutes N` | 5–300 and 1–1440 (defaults 10 and 15). |
| `--server-url URL` | Another RMM origin (HTTPS). |
| `--allow-insecure-localhost` | Allow `http://localhost` servers — local tests only. |

## Deploy without a sudo password (Action1 and other tools)

Installing a root service always needs root. A deployment tool that already runs scripts as root on the computer can
do it, though, with no password typed. The installer asks no questions when run as root (unless
`--prompt-for-token` is given).

**Action1:** its Linux agent runs scripts as root. Create a script under **Script Library** (language: Bash) and run it
on your Linux endpoints or a group:

```bash
set -euo pipefail
installer=$(mktemp /tmp/library-rmm-install.XXXXXXXX)
trap 'rm -f "$installer"' EXIT
curl -fsSL --proto '=https' --max-time 300 -o "$installer" 'https://rmm.parkcountylibrary.org/install.sh'
bash "$installer"
```

Each computer then appears under **Add endpoints → Waiting for approval**. To skip approval, create an enrollment
token (max uses = number of computers, short expiry) and change the last line to
`LIBRARY_RMM_ENROLLMENT_TOKEN='<token>' bash "$installer"`. The token is then stored in Action1's script, so delete or
let the token expire after the rollout. Running the script again on a computer that already has the agent just
updates it and keeps its enrollment. If automatic updates hold the package lock, the installer waits up to 5 minutes.

**Other options:** any root channel works the same way. Examples: Ansible or SSH as root with keys, a sudoers rule
for a deployment account (`NOPASSWD` limited to this command), Landscape, or first-boot scripts (cloud-init,
kickstart, autoinstall). **Do not bake an installed agent into a golden image:** clones would share one device
identity (`/var/lib/library-rmm/agent.json`). Run the installer at first boot instead.

## Install from a downloaded package

```bash
tar -xzf library-rmm-agent-linux-x64.tar.gz
sudo bash library-rmm-agent/install.sh --server-url https://rmm.parkcountylibrary.org
```

`install.sh` checks `agent/LibraryRmm.Agent` against `package-manifest.json` and that the package matches the
processor before changing anything.

## Updates

- **Automatic:** at every service start the agent checks the server for a strictly newer package for its runtime,
  verifies the archive and inner hashes, and hands installation to a transient systemd unit outside its own service,
  so stopping the service cannot kill the update. Enrollment is preserved. Set `"autoUpdate": false` in
  `agent.json` or turn off automatic updates for the computer's group to pin a version.
- **From the console:** **Update agent** queues one at-most-once bash job that runs `install.sh` from the website.
  The bootstrap notices it is running inside the agent's service and continues in a one-time systemd unit
  (`library-rmm-update-…`) that waits 20 s, installs, restarts the service and logs to
  `/var/tmp/library-rmm-update.*/update.log`.

## What works on Linux

| Feature | Linux behavior |
| --- | --- |
| Scripts / run command | bash as root, noninteractive (`DEBIAN_FRONTEND=noninteractive`). A `#!` first line picks another interpreter. Full stdout/stderr retained. |
| Terminal | Persistent bash session (state, `cd`, variables kept). Replies answer `read` and other stdin prompts; bash hides `read -p` prompt text without a TTY, so echo the question first. Background jobs (`&`) are not kept. |
| Inventory | OS, kernel, hardware, CPU/memory, disks and mounts, network adapters, signed-in users, packages (dpkg, rpm, pacman, flatpak, snap), uptime, pending reboot (where the distribution reports it), AD/realm membership. |
| Files / storage | POSIX paths; "This computer" lists real mounted file systems. The operating system trees (`/proc`, `/sys`, `/dev`, `/run`, `/boot`, `/usr`, `/bin`, `/sbin`, `/lib*`, `/etc`, `/snap`) and the agent's own folders cannot be changed; top-level folders such as `/home` or `/var` cannot be deleted or moved. Storage scans skip virtual file systems. Links are never followed. |
| Network scans | Python 3 scanner (ping, TCP connects, ARP neighbors, reverse DNS) with the same read-only behavior and results as Windows. |
| Reboot | A one-time systemd timer (`systemctl reboot` after the delay; cancel locally with `systemctl stop library-rmm-reboot-….timer`), or `shutdown -r` without systemd, plus a `wall` notice. At most once. Not exercised live on the test machine. |
| Remote support | X11 desktop sessions only (see below). |

## Remote support on Linux

- Works on the **signed-in X11 desktop** (Xorg session: Cinnamon, MATE, Xfce, KDE/GNOME on Xorg, …). **Wayland
  sessions, the sign-in screen and root desktops are refused** with a clear message; pick an Xorg session at the
  sign-in screen to allow support.
- The same consent policy as Windows: the approve/decline notice with its 1–300 s countdown (expiry approves,
  closing or declining refuses), or — when an administrator disables the notice — immediate sharing only after the
  visible indicator is on screen. The notice and the always-on indicator run **as the signed-in user** (GTK 3); the
  root helper captures and controls the display through XTest only after consent.
- **Ctrl + Alt + Shift + F12** pressed at the computer ends sharing at once.
- Locked screens are never shared: viewing pauses while the desktop is locked and resumes after unlock.
- Ctrl+Alt+Delete does not exist on Linux; the console disables that button.
- No clipboard or file transfer, as on Windows.

## Uninstall

```bash
sudo bash /opt/library-rmm/uninstall.sh                      # keep enrollment for a later reinstall
```

```bash
sudo bash /opt/library-rmm/uninstall.sh --remove-enrollment  # also delete /var/lib/library-rmm
```

Revoke the endpoint in the console when the computer is retired.

## Troubleshooting

```bash
systemctl status library-rmm-agent
```

```bash
journalctl -u library-rmm-agent -n 100
```

- *"OpenSSL (libssl) is required"*: install `libssl3` (Debian/Ubuntu), `openssl-libs` (Fedora/RHEL), `libopenssl3`
  (openSUSE) or `openssl` (Arch), then re-run the installer.
- Remote support says *Wayland*: sign out and choose the Xorg/X11 session.
- Remote support says *nobody signed in*: support needs a signed-in desktop; the sign-in screen is not shared on
  Linux.

## Building the package

```bash
dotnet publish agent/LibraryRmm.Agent.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o stage/library-rmm-agent/agent
```

```bash
cp installer/linux/install.sh installer/linux/uninstall.sh stage/library-rmm-agent/ && node installer/package-agent.mjs stage/library-rmm-agent server/downloads agent/LibraryRmm.Agent.csproj linux-x64
```

This writes `library-rmm-agent-linux-x64.tar.gz`, its `.sha256` and `manifest-linux-x64.json`; the server serves them
from its downloads folder (restart it after replacing a package). The Docker image builds both Linux runtimes.
Run the agent checks with `dotnet run --project agent/LibraryRmm.Agent.csproj -c Release -- --self-test` (38 checks on
Linux) and the desktop check on an X11 session with `LibraryRmm.Agent --linux-desktop-smoke-test`.
