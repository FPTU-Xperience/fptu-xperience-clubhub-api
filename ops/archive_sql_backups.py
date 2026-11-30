"""Lossless archival of old standalone SQL backup files; no database files touched."""
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import time


def archive_old_backups(root, now=None):
    root = Path(root).resolve(strict=True)
    now = time.time() if now is None else now
    groups = {}
    for path in root.iterdir():
        match = re.fullmatch(r"backup_(ClubReportHub_[A-Za-z0-9]+)_(\d{8}_\d{6})\.bak", path.name)
        if match and stat.S_ISREG(path.lstat().st_mode):
            groups.setdefault(match[1], []).append((match[2], path))
    results = []
    for entries in groups.values():
        for _, source in sorted(entries, reverse=True)[2:]:
            before = source.stat()
            if before.st_mtime >= now - 86400:
                continue
            archive = source.with_suffix(".bak.gz")
            temporary = source.with_suffix(".bak.gz.partial")
            if archive.exists() or temporary.exists():
                raise RuntimeError("An archive/partial already exists; inspect it before retrying: " + source.name)
            if shutil.disk_usage(root).free < 256 * 1024 * 1024:
                raise RuntimeError("Insufficient temporary space; original backups retained")
            digest = hashlib.sha256()
            try:
                with source.open("rb") as original, temporary.open("xb") as raw:
                    with gzip.GzipFile(fileobj=raw, mode="wb", compresslevel=1) as compressed:
                        while chunk := original.read(1024 * 1024):
                            digest.update(chunk)
                            compressed.write(chunk)
                    raw.flush()
                    os.fsync(raw.fileno())
                verified = hashlib.sha256()
                with gzip.open(temporary, "rb") as compressed:
                    while chunk := compressed.read(1024 * 1024):
                        verified.update(chunk)
                after = source.stat()
                if digest.digest() != verified.digest() or (before.st_size, before.st_mtime_ns, before.st_ino) != (after.st_size, after.st_mtime_ns, after.st_ino):
                    raise RuntimeError("Archive verification or source stability failed; original retained")
                if temporary.stat().st_size >= before.st_size:
                    continue
                os.chmod(temporary, stat.S_IMODE(before.st_mode))
                if hasattr(os, "chown"):
                    os.chown(temporary, before.st_uid, before.st_gid)
                os.utime(temporary, ns=(before.st_atime_ns, before.st_mtime_ns))
                os.rename(temporary, archive)
                record = {"source": source.name, "archive": archive.name, "sha256": digest.hexdigest(),
                          "originalBytes": before.st_size, "archiveBytes": archive.stat().st_size,
                          "archivedAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(now))}
                with (root / "backup-archive-manifest.jsonl").open("a", encoding="utf-8") as manifest:
                    manifest.write(json.dumps(record) + "\n")
                    manifest.flush()
                    os.fsync(manifest.fileno())
                if os.name == "posix":
                    directory = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
                    try:
                        os.fsync(directory)
                    finally:
                        os.close(directory)
                source.unlink()
                results.append(record)
            finally:
                temporary.unlink(missing_ok=True)
    return results


if __name__ == "__main__":
    records = archive_old_backups(sys.argv[1])
    print(json.dumps({"archivedFiles": len(records), "verifiedSha256": len(records),
                      "reclaimedBytes": sum(x["originalBytes"] - x["archiveBytes"] for x in records),
                      "latestUncompressedPerDatabase": 2, "databaseFilesModified": False}))
