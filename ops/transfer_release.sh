#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

phase="${1:?Specify source or images}"
[[ "$RELEASE_DIR" == "/${DEPLOY_USER}/fptux/legacy/legacy-api/releases/${GITHUB_SHA}" ]]
[[ "$DEPLOY_USER" =~ ^[a-zA-Z_][a-zA-Z0-9_-]*$ && "$GITHUB_SHA" =~ ^[a-f0-9]{40}$ ]]

transfer_dir="$(mktemp -d "${RUNNER_TEMP:-/tmp}/api-release.XXXXXXXX")"
trap 'rm -rf -- "$transfer_dir"' EXIT
printf '%s\n' 'fptux-production-api ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIMsr8HPTWrwba+Pp9OSrQ2wYRSdbbv+rNonIyP0LlUH0' > "$transfer_dir/known_hosts"
cat > "$transfer_dir/askpass" <<'ASKPASS'
#!/usr/bin/env bash
case "$1" in
  *passphrase*) printf '%s\n' "${DEPLOY_PASSPHRASE:-}" ;;
  *password*) printf '%s\n' "${DEPLOY_PASSWORD:-}" ;;
  *) exit 1 ;;
esac
ASKPASS
chmod 700 "$transfer_dir/askpass"
export SSH_ASKPASS="$transfer_dir/askpass" SSH_ASKPASS_REQUIRE=force DISPLAY=deploy
ssh_options=(-T -o ConnectTimeout=20 -o ServerAliveInterval=15 -o ServerAliveCountMax=3
  -o "UserKnownHostsFile=$transfer_dir/known_hosts" -o HostKeyAlias=fptux-production-api
  -o HostKeyAlgorithms=ssh-ed25519 -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o NumberOfPasswordPrompts=1)
if [[ -n "${DEPLOY_KEY:-}" ]]; then
  printf '%s\n' "$DEPLOY_KEY" | tr -d '\r' > "$transfer_dir/identity"
  ssh_options+=(-i "$transfer_dir/identity")
fi

remote_receiver="$(cat <<'RECEIVE'
set -eu
umask 077
release=$1
digest=$2
name=$3
mkdir -p -- "$release"
test ! -L "$release"
staged=$(mktemp "$release/.upload.XXXXXXXX")
trap 'rm -f -- "$staged"' EXIT
cat > "$staged"
printf '%s  %s\n' "$digest" "$staged" | sha256sum --check --status
if [ "$name" = source ]; then
  tar --extract --gzip --file "$staged" --directory "$release" --no-same-owner
else
  mv -fT -- "$staged" "$release/$name"
fi
printf 'Verified release transfer: %s\n' "$name"
RECEIVE
)"

transfer() {
  local file=$1 name=$2 checksum attempt
  checksum="$(sha256sum "$file" | cut -d ' ' -f 1)"
  for attempt in 1 2 3; do
    if timeout 8m ssh "${ssh_options[@]}" -- "$DEPLOY_USER@$DEPLOY_HOST" \
      "set -- '$RELEASE_DIR' '$checksum' '$name'; $remote_receiver" < "$file"; then
      return 0
    fi
    printf 'Transfer failed for %s (attempt %s/3).\n' "$name" "$attempt" >&2
    if [[ "$attempt" != 3 ]]; then sleep $((attempt * 5)); fi
  done
  return 1
}

case "$phase" in
  source)
    git archive --format=tar.gz --output="$transfer_dir/source.tar.gz" "$GITHUB_SHA"
    transfer "$transfer_dir/source.tar.gz" source
    ;;
  images)
    for file in release-images.tar.gz release-images.json docker-compose.override.yml; do
      transfer "$file" "$file"
    done
    ;;
  *) printf 'Unknown release transfer phase: %s\n' "$phase" >&2; exit 2 ;;
esac
