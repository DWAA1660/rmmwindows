#!/bin/bash
# Library RMM agent setup for Linux, served by the RMM server as /install.sh.
#   curl -fsSL --proto '=https' https://rmm.example.org/install.sh -o /tmp/library-rmm-install.sh && sudo bash /tmp/library-rmm-install.sh
# Picks the x64 or ARM64 package, verifies its SHA-256 against the server's manifest, then runs the package's
# install.sh (which installs missing system libraries and the systemd service). No secret is embedded here or sent
# in a URL. Options are passed through to install.sh (for example --enrollment-token-file FILE or --prompt-for-token).
set -euo pipefail
umask 077
SERVER_URL='__SERVER_ORIGIN__'
DOWNLOAD_ONLY=0
HANDOFF=0
ALLOW_INSECURE=0
passthrough=()
while [ $# -gt 0 ]; do
  case "$1" in
    --server-url) SERVER_URL=${2:-}; shift 2 ;;
    --download-only) DOWNLOAD_ONLY=1; shift ;;
    --handoff) HANDOFF=1; shift ;;   # internal: set only by this script's own systemd handoff
    --allow-insecure-localhost) ALLOW_INSECURE=1; passthrough+=("$1"); shift ;;
    --enrollment-token-file|--poll-seconds|--inventory-minutes|--desktop-libraries) passthrough+=("$1" "${2:-}"); shift 2 ;;
    --prompt-for-token|--no-dependencies) passthrough+=("$1"); shift ;;
    -h|--help) sed -n '2,6p' "$0"; exit 0 ;;
    *) echo "Unknown option $1" >&2; exit 2 ;;
  esac
done
fail() { printf 'Library RMM setup failed: %s\n' "$*" >&2; exit 1; }
SERVER_URL=${SERVER_URL%/}
if [[ "$SERVER_URL" =~ ^https://[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?$ ]]; then :
elif [ "$ALLOW_INSECURE" = 1 ] && [[ "$SERVER_URL" =~ ^http://(localhost|127\.0\.0\.1|\[::1\])(:[0-9]{1,5})?$ ]]; then :
else fail "the server URL must be an HTTPS origin such as https://rmm.example.org."; fi
[ "$DOWNLOAD_ONLY" = 1 ] || [ "$(id -u)" -eq 0 ] || fail "run with sudo: sudo bash $0"
case "$(uname -m)" in x86_64|amd64) RUNTIME=linux-x64 ;; aarch64|arm64) RUNTIME=linux-arm64 ;; *) fail "unsupported processor $(uname -m); x64 and ARM64 are supported." ;; esac
echo "Library RMM setup running as $(id -un) on $(. /etc/os-release 2>/dev/null; echo "${PRETTY_NAME:-Linux}") ($RUNTIME)."

# Started by the agent itself (an RMM job or terminal)? The installer restarts the agent service, which would end
# this script with it. Continue in a one-time transient systemd unit outside the service instead.
if [ "$HANDOFF" = 0 ] && [ "$DOWNLOAD_ONLY" = 0 ] && grep -q 'library-rmm-agent\.service' /proc/self/cgroup 2>/dev/null; then
  for option in ${passthrough[@]+"${passthrough[@]}"}; do
    case "$option" in --prompt-for-token|--enrollment-token-file) fail "an enrollment token cannot be passed through an RMM job; run this as a normal sudo command instead." ;; esac
  done
  command -v systemd-run >/dev/null 2>&1 || fail "systemd-run is required to update from an RMM job."
  handoff=$(mktemp -d /var/tmp/library-rmm-update.XXXXXXXX)
  chmod 0700 "$handoff"
  cp "$0" "$handoff/install.sh"
  unit="library-rmm-update-$(head -c 6 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  systemd-run --unit="$unit" --collect --quiet --description='One-time Library RMM agent update' \
    --property=TimeoutStartSec=30min /bin/bash -c "sleep 20; /bin/bash '$handoff/install.sh' --handoff --server-url '$SERVER_URL' $( [ "$ALLOW_INSECURE" = 1 ] && echo --allow-insecure-localhost ) >'$handoff/update.log' 2>&1; code=\$?; systemctl start library-rmm-agent.service >/dev/null 2>&1; exit \$code"
  echo "Started from an RMM job, so the update continues in the one-time systemd unit $unit outside the agent."
  echo "In about 20 seconds the agent restarts with the new version and reconnects within a minute."
  echo "Local update log: $handoff/update.log"
  exit 0
fi

fetch() { # url output
  local strict=()
  if command -v curl >/dev/null 2>&1; then
    [ "$ALLOW_INSECURE" = 1 ] || strict=(--proto "=https")
    curl -fsSL --retry 2 --max-time 600 ${strict[@]+"${strict[@]}"} -o "$2" "$1"
  elif command -v wget >/dev/null 2>&1; then
    [ "$ALLOW_INSECURE" = 1 ] || strict=(--https-only)
    wget -q --timeout=60 ${strict[@]+"${strict[@]}"} -O "$2" "$1"
  else
    fail "curl or wget is required to download the agent."
  fi
}
for tool in tar gzip sha256sum; do
  command -v "$tool" >/dev/null 2>&1 && continue
  if command -v apt-get >/dev/null 2>&1; then DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -qq tar gzip coreutils
  elif command -v dnf >/dev/null 2>&1; then dnf install -y -q tar gzip coreutils
  elif command -v zypper >/dev/null 2>&1; then zypper --non-interactive install tar gzip coreutils
  elif command -v pacman >/dev/null 2>&1; then pacman -S --noconfirm --needed tar gzip coreutils
  fi
  command -v "$tool" >/dev/null 2>&1 || fail "$tool is required."
done

stage=$(mktemp -d "${TMPDIR:-/tmp}/library-rmm-setup.XXXXXXXX")
fetch "$SERVER_URL/api/agent-download?runtime=$RUNTIME" "$stage/manifest.json" || fail "this server has no Linux agent package for $RUNTIME (or it is unreachable)."
manifest=$(tr -d '\n ' <"$stage/manifest.json")
field() { printf '%s' "$manifest" | grep -o "\"$1\":\"[^\"]*\"" | head -n 1 | cut -d'"' -f4; }
version=$(field version); sha=$(field sha256); url=$(field downloadUrl)
[ "$(field runtime)" = "$RUNTIME" ] && [[ "$sha" =~ ^[0-9a-f]{64}$ ]] && [ "$url" = "/downloads/library-rmm-agent-$RUNTIME.tar.gz" ] &&
  [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]] || fail "the server returned an invalid package manifest. Nothing was installed."
echo "Downloading Library RMM Agent $version ($RUNTIME)..."
fetch "$SERVER_URL$url" "$stage/agent.tar.gz" || fail "download failed."
[ "$(sha256sum "$stage/agent.tar.gz" | cut -d' ' -f1)" = "$sha" ] || fail "package SHA-256 verification failed. Nothing was extracted or installed."
# Refuse links, devices, absolute paths and "..": only plain files and folders under library-rmm-agent/.
# Listings are captured first and searched from here-strings: "tar | grep -q" can lose a match to SIGPIPE under pipefail.
listing=$(tar -tvzf "$stage/agent.tar.gz") || fail "the package is not a valid archive."
names=$(tar -tzf "$stage/agent.tar.gz") || fail "the package is not a valid archive."
types=$(awk '{print substr($1,1,1)}' <<<"$listing")
if grep -qv '^[-d]$' <<<"$types"; then fail "the package contains links or special files."; fi
if grep -Eqv '^library-rmm-agent(/[^/]+)*/?$' <<<"$names"; then fail "the package contains unexpected paths."; fi
if grep -Eq '(^|/)\.\.(/|$)' <<<"$names"; then fail "the package contains unsafe paths."; fi
mkdir "$stage/package"
tar -xzf "$stage/agent.tar.gz" -C "$stage/package" --no-same-owner
package=$stage/package/library-rmm-agent
[ -f "$package/install.sh" ] && [ -f "$package/agent/LibraryRmm.Agent" ] || fail "the verified package is missing installer files."
echo "SHA-256 verified. Setup files: $package"
if [ "$DOWNLOAD_ONLY" = 1 ]; then
  echo "Download-only check complete. Nothing was installed."
  exit 0
fi
exec /bin/bash "$package/install.sh" --server-url "$SERVER_URL" --package-dir "$package" ${passthrough[@]+"${passthrough[@]}"}
