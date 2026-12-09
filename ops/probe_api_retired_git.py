"""Read-only Git provenance diagnosis for the five already selected release folders."""

import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys

from api_artifact_retention import GIT_FILE, RETIRED


SHA = re.compile(r"[0-9a-f]{40}")
REF = re.compile(r"refs/(?:heads|remotes|tags)/[A-Za-z0-9._/-]+")


def read_small_regular(path, maximum):
    if path.resolve(strict=True) != path or path.is_symlink():
        raise ValueError("symbolic_link")
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_size > maximum:
        raise ValueError("unexpected_file_type_or_size")
    return path.read_text(encoding="utf-8")


def classify_git_failure(stderr):
    stderr = stderr.lower()
    for marker, label in (
        ("dubious ownership", "dubious_ownership"),
        ("unsafe repository", "unsafe_repository"),
        ("not a git repository", "not_git_repository"),
        ("needed a single revision", "head_unresolved"),
        ("bad revision", "head_unresolved"),
        ("bad object", "head_object_invalid"),
        ("permission denied", "permission_denied"),
    ):
        if marker in stderr:
            return label
    return "other_git_error_text_omitted"


def query_git(folder, trust_checkout=False):
    args = ["git"]
    if trust_checkout:
        args.extend(("-c", f"safe.directory={folder}"))
    args.extend(("-C", str(folder), "rev-parse", "--verify", "HEAD"))
    env = {**os.environ, "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_OPTIONAL_LOCKS": "0"}
    result = subprocess.run(args, text=True, capture_output=True, check=False, env=env)
    if result.returncode:
        return {"result": classify_git_failure(result.stderr), "exitCode": result.returncode}
    oid = result.stdout.strip()
    return {"result": "resolved", "sha": oid} if SHA.fullmatch(oid) else {"result": "unexpected_stdout_omitted"}


def read_head(git_dir):
    try:
        text = read_small_regular(git_dir / "HEAD", 512).strip()
        if SHA.fullmatch(text):
            return {"kind": "detached", "sha": text}
        if not text.startswith("ref: "):
            return {"kind": "unrecognized_contents_omitted"}
        ref = text.removeprefix("ref: ")
        if not REF.fullmatch(ref) or ".." in Path(ref).parts:
            return {"kind": "unrecognized_reference_omitted"}
        try:
            ref_value = read_small_regular(git_dir / ref, 512).strip()
            if SHA.fullmatch(ref_value):
                return {"kind": "loose_ref", "ref": ref, "sha": ref_value}
            return {"kind": "unrecognized_reference_contents_omitted"}
        except FileNotFoundError:
            packed = read_small_regular(git_dir / "packed-refs", 1024 * 1024)
            for line in packed.splitlines():
                oid, delimiter, name = line.partition(" ")
                if delimiter and name == ref and SHA.fullmatch(oid):
                    return {"kind": "packed_ref", "ref": ref, "sha": oid}
            return {"kind": "ref_missing", "ref": ref}
    except (OSError, ValueError) as error:
        return {"kind": type(error).__name__}


def observe(root):
    release_root = root / "releases"
    if root.resolve(strict=True) != root or release_root.resolve(strict=True) != release_root:
        raise ValueError("release root is not an exact, real path")
    git_present = shutil.which("git") is not None
    print("RETIRED_GIT_OBSERVER", json.dumps({"gitPresent": git_present, "effectiveUid": os.geteuid()}), flush=True)
    for sha in sorted(RETIRED):
        directory = release_root / sha
        if not directory.exists():
            print("RETIRED_GIT_PROBE", sha, '{"release":"absent"}', flush=True)
            continue
        if directory.resolve(strict=True) != directory or not directory.is_dir():
            print("RETIRED_GIT_PROBE", sha, '{"release":"unexpected_path"}', flush=True)
            continue
        git_dir = directory / ".git"
        if not git_dir.exists() or git_dir.is_symlink() or not git_dir.is_dir():
            print("RETIRED_GIT_PROBE", sha, '{"gitMetadata":"absent_or_nonregular"}', flush=True)
            continue
        unknown_count = 0
        reviewed_count = 0
        for path in git_dir.rglob("*"):
            if path.is_symlink():
                unknown_count += 1
            elif path.is_file():
                if GIT_FILE.fullmatch(path.relative_to(git_dir).as_posix()):
                    reviewed_count += 1
                else:
                    unknown_count += 1
        report = {
            "releaseUid": directory.stat().st_uid,
            "gitDirectoryUid": git_dir.stat().st_uid,
            "headMetadata": read_head(git_dir),
            "knownGitFiles": reviewed_count,
            "unknownGitFiles": unknown_count,
        }
        if git_present:
            report.update({
                "normalGit": query_git(directory),
                "perCommandSafeDirectoryGit": query_git(directory, trust_checkout=True),
            })
        print("RETIRED_GIT_PROBE", sha, json.dumps(report, sort_keys=True), flush=True)


if __name__ == "__main__":
    observe(Path(sys.argv[1]))
