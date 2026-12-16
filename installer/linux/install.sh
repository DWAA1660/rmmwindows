#!/bin/bash
# Library RMM agent installer for Linux. Run as root from the extracted package:
#   sudo bash install.sh --server-url https://rmm.example.org
# Installs or updates the library-rmm-agent systemd service. The agent is self-contained (it does not need .NET).
# Missing system libraries are installed with the distribution's package manager. Existing enrollment is preserved;
# credentials are never printed. Only the dedicated /opt/library-rmm and /var/lib/library-rmm directories are changed.
# The computer is never rebooted.
set -euo pipefail
umask 022

SERVICE=library-rmm-agent
UNIT_PATH=/etc/systemd/system/$SERVICE.service
MARKER=.library-rmm-owned.json
PACKAGE_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
SERVER_URL=https://rmm.parkcountylibrary.org
INSTALL_DIR=/opt/library-rmm
DATA_DIR=/var/lib/library-rmm
POLL_SECONDS=10
INVENTORY_MINUTES=15
ALLOW_INSECURE=0
UPDATE=0
PROMPT_TOKEN=0
TOKEN_FILE=
DEPENDENCIES=auto   # auto | skip
DESKTOP=auto        # auto | yes | no

say() { printf '%s\n' "$*"; }
fail() { printf 'Library RMM install failed: %s\n' "$*" >&2; exit 1; }
usage() {
  cat <<'EOF'
Usage: sudo bash install.sh [options]
  --server-url URL            RMM server origin (HTTPS), e.g. https://rmm.example.org
  --enrollment-token-file F   Enroll with a token read from file F (skips console approval)
  --prompt-for-token          Ask for an enrollment token instead of requesting approval
  --no-dependencies           Do not install missing system packages
  --desktop-libraries yes|no  Force installing (or skipping) the X11/GTK libraries used by remote support
  --poll-seconds N            5-300 (default 10)      --inventory-minutes N   1-1440 (default 15)
  --allow-insecure-localhost  Allow http://localhost servers (tests only)
Without a token the computer asks to join and appears under Add endpoints -> Waiting for approval.
An enrollment token can also be passed in the LIBRARY_RMM_ENROLLMENT_TOKEN environment variable.
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --server-url) SERVER_URL=${2:-}; shift 2 ;;
    --install-dir) INSTALL_DIR=${2:-}; shift 2 ;;
    --data-dir) DATA_DIR=${2:-}; shift 2 ;;
    --package-dir) PACKAGE_DIR=${2:-}; shift 2 ;;
    --poll-seconds) POLL_SECONDS=${2:-}; shift 2 ;;
    --inventory-minutes) INVENTORY_MINUTES=${2:-}; shift 2 ;;
    --enrollment-token-file) TOKEN_FILE=${2:-}; shift 2 ;;
    --prompt-for-token) PROMPT_TOKEN=1; shift ;;
    --allow-insecure-localhost) ALLOW_INSECURE=1; shift ;;
    --update) UPDATE=1; shift ;;
    --no-dependencies) DEPENDENCIES=skip; shift ;;
    --desktop-libraries) DESKTOP=${2:-}; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; fail "unknown option $1" ;;
  esac
done

[ "$(id -u)" -eq 0 ] || fail "run this installer as root (sudo bash install.sh ...)."
[ "$(uname -s)" = Linux ] || fail "this package is for Linux."
command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ] || fail "systemd is required (the agent runs as a systemd service)."

# ---- validation (nothing changes before all of it passes) ----
SERVER_URL=${SERVER_URL%/}
if [[ "$SERVER_URL" =~ ^https://[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?$ ]]; then :
elif [ "$ALLOW_INSECURE" = 1 ] && [[ "$SERVER_URL" =~ ^http://(localhost|127\.0\.0\.1|\[::1\])(:[0-9]{1,5})?$ ]]; then :
else fail "--server-url must be an HTTPS origin such as https://rmm.example.org (no path or credentials)."; fi
[[ "$POLL_SECONDS" =~ ^[0-9]+$ ]] && [ "$POLL_SECONDS" -ge 5 ] && [ "$POLL_SECONDS" -le 300 ] || fail "--poll-seconds must be 5-300."
[[ "$INVENTORY_MINUTES" =~ ^[0-9]+$ ]] && [ "$INVENTORY_MINUTES" -ge 1 ] && [ "$INVENTORY_MINUTES" -le 1440 ] || fail "--inventory-minutes must be 1-1440."
case "$DESKTOP" in auto|yes|no) ;; *) fail "--desktop-libraries must be yes or no." ;; esac

check_dir() { # path role
  local path=$1 role=$2
  [[ "$path" =~ ^/[A-Za-z0-9._/-]+$ ]] || fail "$role directory must be an absolute path without spaces or special characters."
  [ "$(basename "$path")" = library-rmm ] || fail "$role directory must be a dedicated folder named library-rmm, never a shared system folder."
  case "$path" in /|/bin*|/boot*|/dev*|/etc|/home|/home/*|/lib*|/proc*|/root*|/run*|/sbin*|/sys*|/tmp*|/usr|/usr/bin*|/usr/lib*|/usr/sbin*)
    fail "$role directory $path is inside a system or home folder." ;; esac
  local walk=$path
  while [ "$walk" != / ]; do [ -L "$walk" ] && fail "$role directory must not pass through a symbolic link ($walk)."; walk=$(dirname "$walk"); done
  [ -e "$path" ] && [ ! -d "$path" ] && fail "$role target $path exists and is not a directory."
  if [ -d "$path" ] && [ -n "$(ls -A "$path" 2>/dev/null)" ]; then
    grep -q "\"directoryRole\":\"$role\"" "$path/$MARKER" 2>/dev/null && [ ! -L "$path/$MARKER" ] ||
      fail "existing non-empty $path is not marked as owned by Library RMM. Nothing was changed."
  fi
}
INSTALL_DIR=${INSTALL_DIR%/}; DATA_DIR=${DATA_DIR%/}
check_dir "$INSTALL_DIR" install
check_dir "$DATA_DIR" data
case "$INSTALL_DIR/" in "$DATA_DIR/"*) fail "install and data directories must be separate." ;; esac
case "$DATA_DIR/" in "$INSTALL_DIR/"*) fail "install and data directories must be separate." ;; esac

SOURCE_EXE=$PACKAGE_DIR/agent/LibraryRmm.Agent
[ -f "$SOURCE_EXE" ] || fail "agent binary not found at $SOURCE_EXE. Extract the whole package first."
case "$(uname -m)" in x86_64|amd64) EXPECTED_RUNTIME=linux-x64 ;; aarch64|arm64) EXPECTED_RUNTIME=linux-arm64 ;; *) fail "unsupported processor $(uname -m); x64 and ARM64 are supported." ;; esac
if [ -f "$PACKAGE_DIR/package-manifest.json" ]; then
  grep -q "\"runtime\":\"$EXPECTED_RUNTIME\"" "$PACKAGE_DIR/package-manifest.json" || fail "this package is not built for $(uname -m) ($EXPECTED_RUNTIME)."
  expected=$(grep -o '"agentSha256":"[0-9a-f]\{64\}"' "$PACKAGE_DIR/package-manifest.json" | cut -d'"' -f4)
  actual=$(sha256sum "$SOURCE_EXE" | cut -d' ' -f1)
  [ -n "$expected" ] && [ "$expected" = "$actual" ] || fail "agent SHA-256 does not match the package manifest."
fi
if [ -f "$UNIT_PATH" ] && ! grep -q "^ExecStart=$INSTALL_DIR/LibraryRmm.Agent " "$UNIT_PATH"; then
  fail "$UNIT_PATH already exists for another path. Refusing to replace it."
fi

# ---- system packages: the agent is self-contained, these are the OS libraries it uses ----
PM=
if command -v apt-get >/dev/null 2>&1; then PM=apt
elif command -v dnf >/dev/null 2>&1; then PM=dnf
elif command -v yum >/dev/null 2>&1; then PM=yum
elif command -v zypper >/dev/null 2>&1; then PM=zypper
elif command -v pacman >/dev/null 2>&1; then PM=pacman
fi
# The cache is read once and searched from a here-string: "ldconfig | grep -q" fails under pipefail when grep stops early.
LDCACHE=$(ldconfig -p 2>/dev/null || /sbin/ldconfig -p 2>/dev/null || true)
have_lib() { grep -q "$1" <<<"$LDCACHE"; }
has_desktop() {
  [ "$DESKTOP" = yes ] && return 0
  [ "$DESKTOP" = no ] && return 1
  ls /usr/share/xsessions/*.desktop /usr/share/wayland-sessions/*.desktop >/dev/null 2>&1 && return 0
  [ "$(systemctl get-default 2>/dev/null)" = graphical.target ]
}
# name:apt:dnf:zypper:pacman ; the check decides whether it is missing.
missing=()
need() { # check-kind value apt dnf zypper pacman
  local kind=$1 value=$2 pkg
  if [ "$kind" = cmd ]; then command -v "$value" >/dev/null 2>&1 && return 0; else have_lib "$value" && return 0; fi
  case "$PM" in apt) pkg=$3 ;; dnf|yum) pkg=$4 ;; zypper) pkg=$5 ;; pacman) pkg=$6 ;; *) pkg=$value ;; esac
  missing+=("$pkg")
}
need lib 'libssl.so.3\|libssl.so.1.1' libssl3 openssl-libs libopenssl3 openssl
need lib libstdc++.so.6 libstdc++6 libstdc++ libstdc++6 gcc-libs
[ -d /etc/ssl/certs ] && [ -n "$(ls -A /etc/ssl/certs 2>/dev/null)" ] || need cmd update-ca-certificates ca-certificates ca-certificates ca-certificates ca-certificates
need cmd setpriv util-linux util-linux util-linux util-linux       # remote support notice runs as the signed-in user
need cmd ip iproute2 iproute iproute2 iproute2                      # network scans
need cmd ping iputils-ping iputils iputils iputils
need cmd python3 python3 python3 python3 python                      # network scans
DESKTOP_LIBS=0
if has_desktop; then
  DESKTOP_LIBS=1
  need lib libX11.so.6 libx11-6 libX11 libX11-6 libx11
  need lib libXtst.so.6 libxtst6 libXtst libXtst6 libxtst
  need lib libXrandr.so.2 libxrandr2 libXrandr libXrandr2 libxrandr
  need lib libXfixes.so.3 libxfixes3 libXfixes libXfixes3 libxfixes
  need lib libgtk-3.so.0 libgtk-3-0 gtk3 libgtk-3-0 gtk3
fi
if [ ${#missing[@]} -gt 0 ]; then
  if [ "$DEPENDENCIES" = skip ] || [ "$UPDATE" = 1 ]; then
    say "Warning: missing system packages were not installed: ${missing[*]}"
  elif [ -z "$PM" ]; then
    say "Warning: no supported package manager (apt, dnf, yum, zypper, pacman). Install these yourself: ${missing[*]}"
  else
    say "Installing system packages with $PM: ${missing[*]}"
    set +e
    case "$PM" in
      # A broken third-party source makes "apt-get update" fail; still try the install with the indexes there are.
      apt) export DEBIAN_FRONTEND=noninteractive
           # Unattended deployments often start while automatic updates hold the dpkg lock: wait up to 5 minutes for it.
           apt-get -o DPkg::Lock::Timeout=300 update -qq || say "Warning: apt-get update reported errors (often one broken third-party source); installing with the existing package lists."
           apt-get -o DPkg::Lock::Timeout=300 install -y -qq --no-install-recommends "${missing[@]}" ;;
      dnf) dnf install -y -q "${missing[@]}" ;;
      yum) yum install -y -q "${missing[@]}" ;;
      zypper) ZYPP_LOCK_TIMEOUT=300 zypper --non-interactive --quiet install --no-recommends "${missing[@]}" ;;
      pacman) pacman -S --noconfirm --needed "${missing[@]}" ;;
    esac
    status=$?
    set -e
    LDCACHE=$(ldconfig -p 2>/dev/null || true)
    [ $status -eq 0 ] || say "Warning: installing system packages failed (exit $status). The agent still installs; features that need them (HTTPS needs OpenSSL, remote support needs X11/GTK, scans need python3) may not work until they are installed."
  fi
fi
have_lib 'libssl.so.3\|libssl.so.1.1' || fail "OpenSSL (libssl) is required for HTTPS and is not installed."

# ---- directories, enrollment ----
install -d -m 0755 -o root -g root "$INSTALL_DIR"
install -d -m 0700 -o root -g root "$DATA_DIR"
printf '{"product":"ParkCountyLibrary.LibraryRmm","directoryRole":"install","schemaVersion":1}' >"$INSTALL_DIR/$MARKER"
printf '{"product":"ParkCountyLibrary.LibraryRmm","directoryRole":"data","schemaVersion":1}' >"$DATA_DIR/$MARKER"
say "Checkpoint: installation directories validated and protected."
chmod 0755 "$SOURCE_EXE" 2>/dev/null || true

config_args=(--write-config --data-dir "$DATA_DIR" --server-url "$SERVER_URL" --poll-seconds "$POLL_SECONDS" --inventory-minutes "$INVENTORY_MINUTES")
[ "$ALLOW_INSECURE" = 1 ] && config_args+=(--allow-insecure-localhost)
token=
if [ ! -f "$DATA_DIR/agent.json" ]; then
  if [ -n "$TOKEN_FILE" ]; then
    [ -f "$TOKEN_FILE" ] || fail "token file $TOKEN_FILE not found."
    token=$(head -n 1 "$TOKEN_FILE")
  elif [ -n "${LIBRARY_RMM_ENROLLMENT_TOKEN:-}" ]; then
    token=$LIBRARY_RMM_ENROLLMENT_TOKEN
  elif [ "$PROMPT_TOKEN" = 1 ]; then
    [ -r /dev/tty ] || fail "--prompt-for-token needs a terminal."
    read -r -s -p 'Enrollment token from the RMM console: ' token </dev/tty; echo
  fi
fi
unset LIBRARY_RMM_ENROLLMENT_TOKEN
if [ -n "$token" ]; then
  printf '%s\n' "$token" | "$SOURCE_EXE" "${config_args[@]}" --enrollment-token-stdin
else
  "$SOURCE_EXE" "${config_args[@]}"
fi
token=

# ---- binary and service ----
if systemctl list-unit-files "$SERVICE.service" >/dev/null 2>&1 && systemctl is-active --quiet "$SERVICE"; then
  say "Checkpoint: stopping the agent service."
  systemctl stop "$SERVICE"
fi
install -m 0755 -o root -g root "$SOURCE_EXE" "$INSTALL_DIR/LibraryRmm.Agent.new"
mv -f "$INSTALL_DIR/LibraryRmm.Agent.new" "$INSTALL_DIR/LibraryRmm.Agent"
[ -f "$PACKAGE_DIR/uninstall.sh" ] && install -m 0755 -o root -g root "$PACKAGE_DIR/uninstall.sh" "$INSTALL_DIR/uninstall.sh"
[ -f "$PACKAGE_DIR/package-manifest.json" ] && install -m 0644 -o root -g root "$PACKAGE_DIR/package-manifest.json" "$INSTALL_DIR/package-manifest.json"
command -v restorecon >/dev/null 2>&1 && restorecon -R "$INSTALL_DIR" >/dev/null 2>&1 || true
say "Checkpoint: agent binary copied."

cat >"$UNIT_PATH.tmp" <<EOF
# Library RMM endpoint agent (written by install.sh; reinstalling replaces it).
[Unit]
Description=Library RMM endpoint agent
Documentation=$SERVER_URL
Wants=network-online.target
After=network-online.target

[Service]
Type=notify
ExecStart=$INSTALL_DIR/LibraryRmm.Agent --data-dir $DATA_DIR
WorkingDirectory=$DATA_DIR
Environment=HOME=/root
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Restart=always
RestartSec=10
TimeoutStopSec=45
KillMode=control-group
UMask=0077

[Install]
WantedBy=multi-user.target
EOF
chmod 0644 "$UNIT_PATH.tmp"
mv -f "$UNIT_PATH.tmp" "$UNIT_PATH"
systemctl daemon-reload
systemctl enable "$SERVICE.service" >/dev/null 2>&1
systemctl restart "$SERVICE.service"
for _ in $(seq 1 30); do systemctl is-active --quiet "$SERVICE" && break; sleep 1; done
systemctl is-active --quiet "$SERVICE" || fail "the $SERVICE service did not start. See: journalctl -u $SERVICE -n 50"
version=$(grep -o '"version":"[^"]*"' "$INSTALL_DIR/package-manifest.json" 2>/dev/null | cut -d'"' -f4 || true)
say "Library RMM agent ${version:+$version }installed and running (systemd service $SERVICE)."
[ "$DESKTOP_LIBS" = 1 ] && say "Remote support works on X11 desktop sessions. Wayland sessions are refused; choose an Xorg session at the sign-in screen to allow it."
say "Logs: journalctl -u $SERVICE    Uninstall: sudo bash $INSTALL_DIR/uninstall.sh"
