#!/usr/bin/env bash
# Exercise the production helper with simulated df/docker; never touch a real VPS.
set -euo pipefail
cd "$(dirname "$0")"
sample_df() {
  [[ $1 != error ]] || return 1
  printf 'Avail IFree Mounted on\n%s %s /\n' "$1" "$2"
}
df() { sample_df "$host_bytes" "$host_inodes"; }
docker() {
  case "$1 $2" in
    'exec clubreporthub-sqlserver') sample_df "$sql_bytes" "$sql_inodes" ;;
    'system df') echo 'mock docker usage' ;;
    *) return 2 ;;
  esac
}
check_case() {
  local sql_bytes=$1 sql_inodes=$2 host_bytes=$3 host_inodes=$4 expected=$5 status=0 output
  output=$(source ./check_backup_storage.sh ./database-backups-not-yet-created 2>&1) || status=$?
  [[ $status == "$expected" && $output == *'SQL staging'* && $output == *'host backups'* ]]
  if [[ $expected != 0 ]]; then [[ $output == *'mock docker usage'* ]]; fi
}
check_case 4096 5 8192 7 0
check_case 0 5 8192 7 1
check_case 4096 0 8192 7 1
check_case 4096 5 0 7 1
check_case 4096 5 8192 0 1
check_case 4096 5 8192 - 1
check_case error 5 8192 7 1
echo '7 backup storage scenarios passed.'