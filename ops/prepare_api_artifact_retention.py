"""Package exact retired Git trees and the reviewed retention script for SSH."""

import base64
import gzip
import json
from pathlib import Path
import subprocess

from api_artifact_retention import RETIRED


def source_tree(sha):
    records = subprocess.check_output(["git", "ls-tree", "-r", "-z", sha]).split(b"\x00")
    tree = {}
    for row in records:
        if not row:
            continue
        header, name = row.split(b"\t", 1)
        mode, kind, digest = header.decode().split(" ")
        if kind == "blob" and mode in {"100644", "100755"}:
            tree[name.decode("utf-8")] = digest
    if not tree:
        raise ValueError(f"No tracked code candidates found for {sha}")
    return tree


def encode(data):
    return base64.b64encode(gzip.compress(data, mtime=0)).decode()


def script_content():
    observer = encode(Path("ops/observe_orphan_api_images.py").read_bytes())
    retention = encode(Path("ops/api_artifact_retention.py").read_bytes())
    revisions = sorted(RETIRED)
    trees_by_revision = [source_tree(sha) for sha in revisions]
    paths = sorted(set().union(*(tree.keys() for tree in trees_by_revision)))
    source_catalog = {"revisions": revisions, "rows": [[path, *[tree.get(path) for tree in trees_by_revision]] for path in paths]}
    trees = encode(json.dumps(source_catalog, separators=(",", ":")).encode())
    shell = f"""set -Eeuo pipefail
case "${{APPLY:-false}}" in
  false|true) apply="${{APPLY:-false}}" ;;
  *) echo 'Unexpected apply input' >&2; exit 2 ;;
esac
release_root="/${{USER}}/fptux/legacy/legacy-api"
printf 'API_ARTIFACT_MODE apply=%s\\n' "$apply"
echo 'CAPACITY_BEFORE'
df -PB1 -- "$release_root/releases"
trap 'echo CAPACITY_AFTER; df -PB1 -- "$release_root/releases" || true' EXIT
python3 -B - "$release_root" "$apply" "${{APPROVED_PLAN:-}}" <<'FPTUX_RETENTION_PY'
import base64, gzip, json, sys, types
def unpack(blob):
    return gzip.decompress(base64.b64decode(blob))
observer = types.ModuleType("observe_orphan_api_images")
sys.modules[observer.__name__] = observer
exec(compile(unpack("{observer}"), "observe_orphan_api_images.py", "exec"), observer.__dict__)
catalog = json.loads(unpack("{trees}"))
PROVEN_SOURCE_TREES = {{
    sha: {{row[0]: row[index] for row in catalog["rows"] if row[index] is not None}}
    for index, sha in enumerate(catalog["revisions"], start=1)
}}
exec(compile(unpack("{retention}"), "api_artifact_retention.py", "exec"), globals())
FPTUX_RETENTION_PY"""
    if len(shell.encode()) > 100_000:
        raise ValueError("SSH script exceeds the safe single-argument size budget")
    return shell


if __name__ == "__main__":
    print("remote_script<<FPTUX_RETENTION_OUTPUT")
    print(script_content())
    print("FPTUX_RETENTION_OUTPUT")
