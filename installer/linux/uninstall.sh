#!/bin/bash
# Removes the Library RMM agent service and program files from this Linux computer.
#   sudo bash /opt/library-rmm/uninstall.sh                      # keeps enrollment (reinstall reconnects as the same endpoint)
#   sudo bash /opt/library-rmm/uninstall.sh --remove-enrollment  # also deletes /var/lib/library-rmm (identity, spooled output)
# Revoke the endpoint in the console as well when the computer is retired.
set -euo pipefail
SERVICE=library-rmm-agent
INSTALL_DIR=/opt/library-rmm
DATA_DIR=/var/lib/library-rmm
REMOVE_ENROLLMENT=0
while [ $# -gt 0 ]; do
  case "$1" in
    --remove-enrollment) REMOVE_ENROLLMENT=1; shift ;;
    --install-dir) INSTALL_DIR=${2:-}; shift 2 ;;
    --data-dir) DATA_DIR=${2:-}; shift 2 ;;
    *) echo "Unknown option $1" >&2; exit 2 ;;
  esac
done
[ "$(id -u)" -eq 0 ] || { echo "Run as root: sudo bash $0" >&2; exit 1; }
owned() { [ "$(basename "$1")" = library-rmm ] && grep -q "\"directoryRole\":\"$2\"" "$1/.library-rmm-owned.json" 2>/dev/null; }

systemctl disable --now "$SERVICE.service" >/dev/null 2>&1 || true
rm -f "/etc/systemd/system/$SERVICE.service"
systemctl daemon-reload || true
# End any remote support helpers that outlived the service.
pkill -f "^$INSTALL_DIR/LibraryRmm.Agent --linux-support-" 2>/dev/null || true
if [ -d "$INSTALL_DIR" ]; then
  owned "$INSTALL_DIR" install && rm -rf --one-file-system -- "$INSTALL_DIR" || echo "Left $INSTALL_DIR in place: it is not marked as a Library RMM install folder."
fi
if [ "$REMOVE_ENROLLMENT" = 1 ] && [ -d "$DATA_DIR" ]; then
  owned "$DATA_DIR" data && rm -rf --one-file-system -- "$DATA_DIR" || echo "Left $DATA_DIR in place: it is not marked as a Library RMM data folder."
fi
echo "Library RMM agent removed.$([ "$REMOVE_ENROLLMENT" = 1 ] || echo " Enrollment kept in $DATA_DIR (use --remove-enrollment to delete it).")"
