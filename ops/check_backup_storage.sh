#!/usr/bin/env bash
# Read-only preflight for the existing SQL Server container and host backup path.
set -euo pipefail

check_path() {
  local label=$1 path=$2 report avail ifree mount
  shift 2
  # Optional command prefix runs df in the SQL container, not on the SSH host.
  if ! report=$("$@" df -B1 --output=avail,iavail,target -- "$path"); then
    printf '[backup-storage] %s path=%s: cannot read Avail/IFree\n' "$label" "$path" >&2
    return 1
  fi
  read -r avail ifree mount <<< "${report##*$'\n'}"
  printf '[backup-storage] %s path=%s mount=%s Avail(bytes)=%s IFree=%s\n' "$label" "$path" "$mount" "$avail" "$ifree"
  if [[ ! $avail =~ ^[0-9]+$ || ! $ifree =~ ^[0-9]+$ || $avail == 0 || $ifree == 0 ]]; then
    echo "[backup-storage] $label: no usable space/inodes, or counters unavailable; refusing deployment." >&2
    return 1
  fi
}

backup_root=${1:?host backup directory required}
# On first backup the destination directory does not exist yet; probe its parent.
host_path=$backup_root
if [[ ! -e $host_path ]]; then host_path=$(dirname -- "$host_path"); fi
failed=0
check_path 'SQL staging' /tmp docker exec clubreporthub-sqlserver || failed=1
check_path 'host backups' "$host_path" || failed=1
if (( failed )); then
  echo '[backup-storage] Docker disk usage on VPS (read-only):' >&2
  docker system df >&2 || true
  exit 1
fi