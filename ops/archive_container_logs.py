"""Lossless rotation of two owned Docker JSON logs, with a brief paused tail copy."""
import gzip
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time
import uuid


ALLOWED = {"clubreporthub-admin", "clubreporthub-activity"}
RESERVE = 256 * 1024 * 1024


class DockerRuntime:
    def describe(self, name):
        value = subprocess.check_output(["docker", "inspect", "--format",
            "{{.Id}}\n{{.Name}}\n{{.LogPath}}\n{{.State.Running}}\n{{.State.Paused}}", name], text=True).splitlines()
        identity, actual, path, running, paused = value
        expected = Path("/var/lib/docker/containers") / identity / (identity + "-json.log")
        if actual != "/" + name or Path(path) != expected or running != "true":
            raise RuntimeError("Unexpected container identity, log location or running state")
        return identity, Path(path), paused == "true"

    def pause(self, name):
        subprocess.run(["docker", "pause", name], check=True, capture_output=True)

    def resume(self, name):
        subprocess.run(["docker", "unpause", name], check=True, capture_output=True)


def read_exact(source, length, sink, digests, archive_root):
    remaining = length
    while remaining:
        if shutil.disk_usage(archive_root).free < RESERVE:
            raise RuntimeError("Archive reserve reached; original log retained")
        chunk = source.read(min(1024 * 1024, remaining))
        if not chunk:
            raise RuntimeError("Log changed or ended during archival")
        for digest in digests:
            digest.update(chunk)
        sink.write(chunk)
        remaining -= len(chunk)


def verify(source, length, expected):
    digest = hashlib.sha256()
    remaining = length
    while remaining:
        chunk = source.read(min(1024 * 1024, remaining))
        if not chunk:
            raise RuntimeError("Archive verification ended early")
        digest.update(chunk)
        remaining -= len(chunk)
    if digest.digest() != expected:
        raise RuntimeError("Archive byte verification failed")


def archive_log(name, archive_root, runtime):
    if name not in ALLOWED:
        raise ValueError("Only the two named application logs may be rotated")
    root = Path(archive_root).resolve(strict=True)
    os.chmod(root, 0o700)
    identity, path, paused = runtime.describe(name)
    if paused or path.is_symlink() or not path.is_file():
        raise RuntimeError("Container already paused or log is not a regular file")
    archive = root / (name + "-" + time.strftime("%Y%m%dT%H%M%SZ", time.gmtime()) + "-" + uuid.uuid4().hex[:8] + ".json.log.gz")
    temporary = archive.with_suffix(".gz.partial")
    held = False
    try:
        with path.open("r+b", buffering=0) as source, temporary.open("xb") as raw:
            os.chmod(temporary, 0o600)
            initial = os.fstat(source.fileno())
            full = hashlib.sha256()
            with gzip.GzipFile(fileobj=raw, mode="wb", compresslevel=1, mtime=0) as compressed:
                read_exact(source, initial.st_size, compressed, [full], root)
            raw.flush()
            os.fsync(raw.fileno())
            prefix_end = raw.tell()
            prefix_digest = full.digest()
            with gzip.open(temporary, "rb") as restored:
                verify(restored, initial.st_size, prefix_digest)
                if restored.read(1):
                    raise RuntimeError("Unexpected prefix archive data")
            # Check the still-live source prefix before pausing the small tail.
            source.seek(0)
            verify(source, initial.st_size, prefix_digest)
            runtime.pause(name)
            held = True
            current_id, current_path, current_paused = runtime.describe(name)
            if (current_id, current_path, current_paused) != (identity, path, True):
                raise RuntimeError("Container changed before rotation")
            tail_start = os.fstat(source.fileno())
            if tail_start.st_ino != initial.st_ino or tail_start.st_size < initial.st_size:
                raise RuntimeError("Log was replaced or truncated externally")
            source.seek(initial.st_size)
            tail_digest = hashlib.sha256()
            tail_size = tail_start.st_size - initial.st_size
            with gzip.GzipFile(fileobj=raw, mode="wb", compresslevel=1, mtime=0) as compressed:
                read_exact(source, tail_size, compressed, [full, tail_digest], root)
            raw.flush()
            os.fsync(raw.fileno())
            with temporary.open("rb") as tail_raw:
                tail_raw.seek(prefix_end)
                with gzip.GzipFile(fileobj=tail_raw, mode="rb") as restored:
                    verify(restored, tail_size, tail_digest.digest())
                    if restored.read(1):
                        raise RuntimeError("Unexpected tail archive data")
            final = os.fstat(source.fileno())
            latest = path.stat()
            if (final.st_ino, final.st_size, final.st_mtime_ns) != (tail_start.st_ino, tail_start.st_size, tail_start.st_mtime_ns) or latest.st_ino != final.st_ino:
                raise RuntimeError("Log changed while paused; original retained")
            raw.close()
            os.rename(temporary, archive)
            record = {"container": name, "containerId": identity, "archive": archive.name,
                      "originalBytes": final.st_size, "archiveBytes": archive.stat().st_size,
                      "sha256": full.hexdigest(), "pausedTailBytes": tail_size,
                      "prefixAndTailVerified": True, "databaseFilesModified": False}
            with (root / "manifest.jsonl").open("a", encoding="utf-8") as manifest:
                manifest.write(json.dumps(record) + "\n")
                manifest.flush()
                os.fsync(manifest.fileno())
            if os.name == "posix":
                directory = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
                try:
                    os.fsync(directory)
                finally:
                    os.close(directory)
            # Docker's append-only writer keeps the original inode and permissions.
            source.truncate(0)
            os.fsync(source.fileno())
        return record
    finally:
        if held:
            runtime.resume(name)
        temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    def stop(signum, frame):
        raise SystemExit(128 + signum)
    signal.signal(signal.SIGTERM, stop)
    destination = Path(sys.argv[1])
    destination.mkdir(mode=0o700, parents=True, exist_ok=True)
    for container in sorted(ALLOWED):
        print(json.dumps(archive_log(container, destination, DockerRuntime())), flush=True)
