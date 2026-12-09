"""Keep the active API release and one previously healthy rollback target."""

import argparse
import json
from pathlib import Path
import re
import stat
import subprocess
import uuid

from release_images import ARCHIVE, MANIFEST, OVERRIDE, digest, image_name


APP_SERVICES = {
    "activity-service", "admin-service", "api-gateway", "auth-service",
    "club-service", "export-service", "finance-service", "kpi-grpc-service",
    "notification-service", "report-service",
}
SHA = re.compile(r"[0-9a-f]{40}")
IMAGE_ID = re.compile(r"sha256:[0-9a-f]{64}")


def release_directory(root, sha):
    releases = root / "releases"
    if root == root.parent or releases.is_symlink() or not SHA.fullmatch(sha):
        raise ValueError("Unexpected release location or revision")
    path = releases / sha
    if path.is_symlink() or not path.is_dir():
        raise ValueError("Release must be a real versioned directory")
    return path


def target(root, name):
    link = root / name
    if not link.is_symlink():
        if link.exists():
            raise ValueError(f"{name} must be a versioned release symlink")
        return None
    resolved = link.resolve(strict=True)
    if resolved.parent != root / "releases" or release_directory(root, resolved.name) != resolved:
        raise ValueError(f"{name} must target a direct versioned release")
    regular_file(resolved / "docker-compose.yml")
    return resolved


def regular_file(path):
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise ValueError(f"{path.name} must be a standalone regular artifact")


def rollback_target(root, incoming):
    current = target(root, "current")
    if current and current.name == incoming:
        saved = target(root, "previous")
        return saved if saved != current else None
    return current


def update_link(root, name, release):
    link = root / name
    if release is None:
        link.unlink(missing_ok=True)
        return
    temporary = root / f".{name}-{uuid.uuid4().hex}"
    temporary.symlink_to(release, target_is_directory=True)
    try:
        temporary.replace(link)
    finally:
        temporary.unlink(missing_ok=True)


def publish(root, sha):
    incoming = release_directory(root, sha)
    regular_file(incoming / "docker-compose.yml")
    read_manifest(incoming)
    old_previous = target(root, "previous")
    previous = rollback_target(root, sha)
    update_link(root, "previous", previous)
    try:
        update_link(root, "current", incoming)
    except OSError:
        update_link(root, "previous", old_previous)
        raise
    return incoming, previous


def read_manifest(release):
    path = release / MANIFEST
    regular_file(path)
    manifest = json.loads(path.read_text(encoding="utf-8"))
    if manifest.get("version") != 1 or manifest.get("sha") != release.name:
        raise ValueError("Release manifest revision does not match its directory")
    images = manifest.get("images")
    if not isinstance(images, dict) or not images:
        raise ValueError("Release manifest has no application images")
    for service, row in images.items():
        if (
            not re.fullmatch(r"[a-z0-9][a-z0-9-]*", service)
            or row.get("name") != image_name(service, release.name)
            or not IMAGE_ID.fullmatch(row.get("id", ""))
        ):
            raise ValueError("Unexpected immutable image reference")
    return manifest


def docker_snapshot():
    containers = subprocess.check_output(["docker", "ps", "-aq"], text=True).split()
    used = set()
    if containers:
        used.update(subprocess.check_output([
            "docker", "container", "inspect", "--format", "{{.Image}}", *containers,
        ], text=True).split())
    inventory = subprocess.check_output([
        "docker", "image", "ls", "--no-trunc", "--format", "{{.Repository}}:{{.Tag}} {{.ID}}",
    ], text=True)
    tags = dict(line.split() for line in inventory.splitlines() if line.strip())
    return used, tags


def retire_old_artifacts(root, snapshot=docker_snapshot, remove=None):
    current = target(root, "current")
    previous = target(root, "previous")
    if current is None:
        raise ValueError("No healthy release is published")
    kept = {path for path in (current, previous) if path is not None}
    used, tags = snapshot()
    protected = set(used)
    for release in kept:
        for row in read_manifest(release)["images"].values():
            if tags.get(row["name"]) != row["id"]:
                raise ValueError("A kept release is missing an expected immutable image")
            protected.add(row["id"])
    if remove is None:
        def remove(tag):
            subprocess.run(["docker", "image", "rm", "--no-prune", tag], check=True)

    for release in sorted((root / "releases").iterdir()):
        if release in kept or release.is_symlink() or not release.is_dir() or not SHA.fullmatch(release.name):
            continue
        try:
            manifest = read_manifest(release)
        except (OSError, ValueError, AttributeError, TypeError) as error:
            print(f"Retained unverified release artifacts: {release.name} ({error})")
            continue
        archive = release / ARCHIVE
        if archive.exists() or archive.is_symlink():
            regular_file(archive)
            if digest(archive) == manifest.get("archiveSha256"):
                archive.unlink()
            else:
                print(f"Retained archive with unexpected checksum: {release.name}")
        for service, row in manifest["images"].items():
            tag, identity = row["name"], row["id"]
            if service in APP_SERVICES and identity not in protected and tags.get(tag) == identity:
                remove(tag)
        # Retire only the runnable deployment definition. Manifests, source,
        # database files, backups, uploads and unknown additions are preserved.
        for name in (OVERRIDE, "docker-compose.yml"):
            artifact = release / name
            if artifact.exists() or artifact.is_symlink():
                regular_file(artifact)
                artifact.unlink()
        print(f"Retired old API rollback artifacts: {release.name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("operation", choices=["rollback-target", "publish", "retire"])
    parser.add_argument("root", type=Path)
    parser.add_argument("sha", nargs="?")
    args = parser.parse_args()
    root = args.root.resolve(strict=True)
    if args.operation == "rollback-target":
        release = rollback_target(root, args.sha)
        if release is not None:
            print(release)
    elif args.operation == "publish":
        current, previous = publish(root, args.sha)
        print(json.dumps({"current": current.name, "previous": previous.name if previous else None}))
    else:
        retire_old_artifacts(root)
