"""Losslessly rotate the two explicitly owned Docker JSON logs."""

import argparse
import contextlib
from dataclasses import dataclass
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import sys
import time
import uuid


SQL = "clubreporthub-sqlserver"
MONGO = "fptux-recommendation-recommendation-mongo-1"
ALLOWED = (SQL, MONGO)
DESTINATION = Path("/var/log/fptux-deploy-archive")
FLOOR = 512 * 1024**2
CHUNK = 1024**2
METADATA_MARGIN = 64 * 1024


@dataclass(frozen=True)
class Container:
    name: str
    identity: str
    log: Path
    running: bool
    paused: bool


class DockerRuntime:
    def describe(self, name):
        identity, actual, path, status, paused, driver = subprocess.check_output(
            ["docker", "inspect", "--type", "container", "--format",
             "{{.Id}}\n{{.Name}}\n{{.LogPath}}\n{{.State.Status}}\n"
             "{{.State.Paused}}\n{{.HostConfig.LogConfig.Type}}", name],
            text=True, timeout=5,
        ).splitlines()
        expected = Path("/var/lib/docker/containers") / identity / (identity + "-json.log")
        if (not re.fullmatch(r"[0-9a-f]{64}", identity) or actual.removeprefix("/") not in ALLOWED
                or name not in (actual.removeprefix("/"), identity)
                or driver != "json-file" or Path(path) != expected):
            raise RuntimeError("Unexpected container identity, JSON log location or driver")
        return Container(actual[1:], identity, expected, status == "running", paused == "true")

    def pause(self, identity):
        subprocess.run(["docker", "pause", identity], check=True, capture_output=True, timeout=5)

    def resume_if_paused(self, identity):
        for _ in range(3):
            try:
                if not self.describe(identity).paused:
                    return
                subprocess.run(["docker", "unpause", identity], check=True, capture_output=True, timeout=5)
            except subprocess.SubprocessError:
                time.sleep(0.1)
        if self.describe(identity).paused:
            raise RuntimeError("The exact container is still paused after unpause attempts")


def space(path):
    if os.geteuid() != 0:
        raise RuntimeError("Physical-block accounting requires root")
    blocks = os.statvfs(path)
    return blocks.f_bfree * blocks.f_frsize, blocks.f_bavail * blocks.f_frsize


def check_budget(root, next_write=0):
    physical, _ = space(root)
    if physical - next_write - METADATA_MARGIN < FLOOR:
        raise RuntimeError("512 MiB physical floor would be breached; original retained")


class BudgetedWriter:
    def __init__(self, file, root):
        self.file = file
        self.root = root

    def write(self, value):
        check_budget(self.root, len(value))
        written = self.file.write(value)
        if written != len(value):
            raise RuntimeError("Short archive write; original retained")
        return written

    def flush(self):
        self.file.flush()
        os.fsync(self.file.fileno())
        check_budget(self.root)


def file_state(source, path):
    opened = os.fstat(source.fileno())
    named = path.stat(follow_symlinks=False)
    if (not stat.S_ISREG(opened.st_mode) or not stat.S_ISREG(named.st_mode)
            or opened.st_nlink != 1 or (opened.st_dev, opened.st_ino) != (named.st_dev, named.st_ino)):
        raise RuntimeError("Docker log is no longer the same regular file")
    return opened.st_dev, opened.st_ino, opened.st_size, opened.st_mtime_ns


def transfer(source, length, hashes, *, sink=None, deadline=None):
    remaining = length
    while remaining:
        if deadline is not None and time.monotonic() >= deadline:
            raise RuntimeError("Paused log verification exceeded its time budget")
        chunk = source.read(min(CHUNK, remaining))
        if not chunk:
            raise RuntimeError("Log or archive ended early")
        for digest in hashes:
            digest.update(chunk)
        if sink is not None:
            sink.write(chunk)
        remaining -= len(chunk)


def verify_archive(path, offset, length, expected, deadline=None):
    verified = hashlib.sha256()
    with path.open("rb") as raw:
        raw.seek(offset)
        with gzip.GzipFile(fileobj=raw, mode="rb") as restored:
            transfer(restored, length, (verified,), deadline=deadline)
            if restored.read(1) or verified.digest() != expected:
                raise RuntimeError("Archive length or SHA-256 mismatch")


def same_container(runtime, expected):
    current = runtime.describe(expected.name)
    if (current.identity, current.log) != (expected.identity, expected.log):
        raise RuntimeError("Container identity or log path changed")
    return current


@contextlib.contextmanager
def paused_container(runtime, expected):
    early = expected.name == MONGO
    acquire_until = time.monotonic() + (75 if early else 5)
    pause_requested = False
    try:
        while True:
            current = same_container(runtime, expected)
            if current.paused:
                raise RuntimeError("Container was paused outside this recovery")
            if current.running:
                pause_requested = True
                try:
                    runtime.pause(expected.identity)
                except subprocess.CalledProcessError:
                    if not early:
                        raise
                else:
                    break
            if not early or time.monotonic() >= acquire_until:
                raise RuntimeError("Could not pause the exact container within the retry window")
            time.sleep(0.1)
        if not same_container(runtime, expected).paused:
            raise RuntimeError("Container did not stay paused")
        yield time.monotonic() + (180 if early else 30)
    finally:
        if pause_requested:
            runtime.resume_if_paused(expected.identity)


def persist(temporary, archive, manifest, record, root):
    check_budget(root, METADATA_MARGIN)
    temporary.rename(archive)
    flags = os.O_WRONLY | os.O_APPEND | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0)
    with os.fdopen(os.open(manifest, flags, 0o600), "a", encoding="utf-8") as log:
        if not stat.S_ISREG(os.fstat(log.fileno()).st_mode):
            raise RuntimeError("Archive manifest is not a regular file")
        log.write(json.dumps(record) + "\n")
        log.flush()
        os.fsync(log.fileno())
    if hasattr(os, "O_DIRECTORY"):
        directory = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)


def archive_log(name, root, runtime, expected=None):
    if name not in ALLOWED or (expected is not None and expected.name != name):
        raise ValueError("Container is outside the recovery allowlist")
    container = same_container(runtime, expected) if expected else runtime.describe(name)
    if container.paused or (name == SQL and not container.running):
        raise RuntimeError("Unexpected SQL running state or pre-existing pause")
    check_budget(root)
    archive = root / f"{name}-{uuid.uuid4().hex}.json.log.gz"
    temporary = archive.with_suffix(".partial")
    nofollow = getattr(os, "O_NOFOLLOW", 0)
    try:
        with open(container.log, "r+b", buffering=0,
                  opener=lambda path, flags: os.open(path, flags | nofollow)) as source, \
                open(temporary, "xb", buffering=0,
                     opener=lambda path, flags: os.open(path, flags, 0o600)) as raw:
            initial = file_state(source, container.log)
            full = hashlib.sha256()
            prefix = initial[2] if name == SQL else 0
            output = BudgetedWriter(raw, root)
            if prefix:
                with gzip.GzipFile(fileobj=output, mode="wb", compresslevel=1, mtime=0) as compressed:
                    transfer(source, prefix, (full,), sink=compressed)
                output.flush()
                verify_archive(temporary, 0, prefix, full.digest())
            offset = raw.tell()
            with paused_container(runtime, container) as deadline:
                stable = file_state(source, container.log)
                time.sleep(0.2)
                if file_state(source, container.log) != stable or stable[:2] != initial[:2] or stable[2] < prefix:
                    raise RuntimeError("Docker logger was not quiescent after pausing")
                tail = stable[2] - prefix
                source.seek(prefix)
                tail_hash = hashlib.sha256()
                with gzip.GzipFile(fileobj=output, mode="wb", compresslevel=1, mtime=0) as compressed:
                    transfer(source, tail, (full, tail_hash), sink=compressed, deadline=deadline)
                output.flush()
                verify_archive(temporary, offset, tail, tail_hash.digest(), deadline)
                source.seek(0)
                verified_source = hashlib.sha256()
                transfer(source, stable[2], (verified_source,), deadline=deadline)
                if verified_source.digest() != full.digest() or file_state(source, container.log) != stable:
                    raise RuntimeError("Source changed before the archive was committed")
                if raw.tell() >= stable[2]:
                    raise RuntimeError("Archive cannot reclaim space; original retained")
                record = {"container": name, "containerId": container.identity, "archive": archive.name,
                          "originalBytes": stable[2], "archiveBytes": raw.tell(), "sha256": full.hexdigest()}
                raw.close()
                persist(temporary, archive, root / "manifest.jsonl", record, root)
                check_budget(root)
                if (time.monotonic() >= deadline or not same_container(runtime, container).paused
                        or file_state(source, container.log) != stable):
                    raise RuntimeError("Source changed after the archive was persisted; original retained")
                source.truncate(0)
                os.fsync(source.fileno())
                return record
    finally:
        temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    os.umask(0o077)
    root_device = Path("/").stat().st_dev
    parent = DESTINATION.parent.resolve(strict=True)
    if parent != DESTINATION.parent or parent.stat().st_dev != root_device:
        raise RuntimeError("Archive destination must be on the expected durable root filesystem")
    physical, available = space(parent)
    runtime = DockerRuntime()
    observed = {}
    for name in ALLOWED:
        current = runtime.describe(name)
        observed[name] = current
        log = current.log.stat(follow_symlinks=False)
        if (current.paused or not stat.S_ISREG(log.st_mode) or log.st_nlink != 1 or log.st_dev != root_device
                or current.log.resolve(strict=True) != current.log):
            raise RuntimeError("Unexpected source log or pre-existing container pause")
        print(json.dumps({"container": name, "id": current.identity, "log": str(current.log),
                          "physicalFreeBytes": physical, "availableBytes": available,
                          "physicalFloorBytes": FLOOR, "budgetBytes": max(0, physical - FLOOR - METADATA_MARGIN)}),
              flush=True)
    if not args.apply:
        return 0
    check_budget(parent)
    DESTINATION.mkdir(mode=0o700, exist_ok=True)
    directory = DESTINATION.stat(follow_symlinks=False)
    if (not stat.S_ISDIR(directory.st_mode) or stat.S_IMODE(directory.st_mode) != 0o700
            or directory.st_uid != 0 or directory.st_dev != root_device):
        raise RuntimeError("Archive directory must be root-owned, mode 0700 and on root")
    failed = False
    for name in ALLOWED:
        try:
            print(json.dumps(archive_log(name, DESTINATION, runtime, observed[name])), flush=True)
        except (OSError, EOFError, RuntimeError, subprocess.SubprocessError) as error:
            failed = True
            print(f"{name}: {error}", file=sys.stderr, flush=True)
    return int(failed)


if __name__ == "__main__":
    def terminate(signum, _frame):
        raise SystemExit(128 + signum)

    signal.signal(signal.SIGTERM, terminate)
    signal.signal(signal.SIGHUP, terminate)
    sys.exit(main())
