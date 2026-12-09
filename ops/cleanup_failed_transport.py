"""Guarded cleanup of the two failed API release transport archives."""

from contextlib import ExitStack
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import sys


ARCHIVE = "release-images.tar.gz"
MANIFEST = "release-images.json"
EXPECTED_DIGESTS = {
    "3e05f12d61c1b751332663c5815a4e8601705fca": "55116afa4a6d8e207c36b3d681480b188236b826ecf6d4eb9e3d2de8e5f09b55",
    "6fbf87457d20808f956780c0619a153066e352b0": "8bd847dcd03ce36874b72652833b274a81a7ff613926872925131d6738a9e8fa",
}


def docker_output(*args):
    return subprocess.check_output(["docker", *args], text=True).splitlines()


def check_release_references(root):
    releases = root / "releases"
    protected = set()
    for name in ("current", "previous"):
        link = root / name
        try:
            info = link.lstat()
        except FileNotFoundError:
            print("RELEASE_REFERENCE", name, "absent", flush=True)
            continue
        if not stat.S_ISLNK(info.st_mode):
            raise ValueError(f"Unexpected release reference {name}")
        destination = link.resolve(strict=True)
        if destination.parent != releases or not destination.is_dir():
            raise ValueError(f"Release reference {name} points outside {releases}")
        print("RELEASE_REFERENCE", name, destination.name, flush=True)
        protected.add(destination.name)

    container_ids = docker_output("ps", "-aq")
    if container_ids:
        for entry in docker_output(
            "inspect", "--format",
            '{{.Config.Image}}|{{index .Config.Labels "com.docker.compose.project.working_dir"}}',
            *container_ids,
        ):
            image, delimiter, working_dir = entry.partition("|")
            if not delimiter:
                raise ValueError("Unexpected Docker inspect result")
            protected.add(image.rsplit(":", 1)[-1])
            if working_dir and working_dir != "<no value>":
                actual = Path(working_dir).resolve()
                for sha in EXPECTED_DIGESTS:
                    release = releases / sha
                    if actual == release or release in actual.parents:
                        protected.add(sha)
    image_tags = docker_output("image", "ls", "--all", "--format", "{{.Repository}}:{{.Tag}}")
    protected.update(image.rsplit(":", 1)[-1] for image in image_tags)
    if blocked := protected.intersection(EXPECTED_DIGESTS):
        raise ValueError(f"Transport archive still referenced: {', '.join(sorted(blocked))}")
    print("REFERENCES_CHECKED", f"all_containers={len(container_ids)}", f"stored_tags={len(image_tags)}", flush=True)


def signature(info):
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns, info.st_nlink


def path_signature(directory_fd, name):
    try:
        return signature(os.stat(name, dir_fd=directory_fd, follow_symlinks=False))
    except FileNotFoundError:
        return None


def regular_file(stack, directory_fd, name):
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory_fd)
    source = stack.enter_context(os.fdopen(fd, "rb"))
    info = os.fstat(source.fileno())
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise ValueError(f"{name} must be a regular, single-link file")
    if path_signature(directory_fd, name) != signature(info):
        raise ValueError(f"{name} changed while it was being opened")
    return source, info


@dataclass
class VerifiedArchive:
    path: Path
    directory_fd: int
    manifest_signature: tuple
    archive_signature: tuple | None
    allocated_bytes: int
    digest: str

    def check_unchanged(self):
        directory = self.path.parent
        expected = os.fstat(self.directory_fd)
        actual = directory.lstat()
        if (
            directory.resolve(strict=True) != directory
            or not stat.S_ISDIR(actual.st_mode)
            or (actual.st_dev, actual.st_ino) != (expected.st_dev, expected.st_ino)
        ):
            raise ValueError(f"Release directory changed: {directory}")
        if path_signature(self.directory_fd, MANIFEST) != self.manifest_signature:
            raise ValueError(f"Manifest changed: {directory / MANIFEST}")
        if path_signature(self.directory_fd, ARCHIVE) != self.archive_signature:
            raise ValueError(f"Archive changed: {self.path}")


def verify_archive(stack, releases, sha, expected_digest):
    folder = releases / sha
    if folder.resolve(strict=True) != folder:
        raise ValueError(f"Release path contains a symlink: {folder}")
    directory_fd = os.open(folder, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    stack.callback(os.close, directory_fd)
    with ExitStack() as reading:
        source, info = regular_file(reading, directory_fd, MANIFEST)
        if info.st_size > 1024 * 1024:
            raise ValueError(f"Unexpected manifest size: {folder / MANIFEST}")
        manifest = json.load(source)
        if (
            not isinstance(manifest, dict)
            or type(manifest.get("version")) is not int
            or manifest.get("version") != 1
            or manifest.get("sha") != sha
            or manifest.get("archiveSha256") != expected_digest
        ):
            raise ValueError(f"Pinned manifest does not match release {sha}")
        manifest_signature = signature(info)
        path = folder / ARCHIVE
        if path_signature(directory_fd, ARCHIVE) is None:
            verified = VerifiedArchive(path, directory_fd, manifest_signature, None, 0, expected_digest)
            verified.check_unchanged()
            print("TRANSPORT_ALREADY_ABSENT", sha, path, flush=True)
            return verified

        source, info = regular_file(reading, directory_fd, ARCHIVE)
        digest = hashlib.sha256()
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
        if digest.hexdigest() != expected_digest or signature(os.fstat(source.fileno())) != signature(info):
            raise ValueError(f"Archive checksum or identity changed: {path}")
        verified = VerifiedArchive(path, directory_fd, manifest_signature, signature(info), info.st_blocks * 512, expected_digest)
        verified.check_unchanged()
        print(
            "TRANSPORT_VERIFIED", sha, path, f"sha256={expected_digest}", f"inode={info.st_ino}",
            f"mtime_ns={info.st_mtime_ns}", f"logical_bytes={info.st_size}",
            f"allocated_bytes={verified.allocated_bytes}", flush=True,
        )
        return verified


def execute(root, apply=False):
    releases = root / "releases"
    if root.resolve(strict=True) != root or releases.resolve(strict=True) != releases or not releases.is_dir():
        raise ValueError("Release root must be a real absolute directory without symlinks")
    check_release_references(root)
    with ExitStack() as stack:
        verified = [verify_archive(stack, releases, sha, digest) for sha, digest in EXPECTED_DIGESTS.items()]
        for archive in verified:
            archive.check_unchanged()
        print("TRANSPORT_PLAN", f"apply={apply}", f"allocated_bytes={sum(item.allocated_bytes for item in verified)}", flush=True)
        if not apply:
            return
        for archive in verified:
            if archive.archive_signature is None:
                continue
            check_release_references(root)
            archive.check_unchanged()
            os.unlink(ARCHIVE, dir_fd=archive.directory_fd)
            if path_signature(archive.directory_fd, ARCHIVE) is not None:
                raise ValueError(f"Archive still exists after unlink: {archive.path}")
            print("TRANSPORT_UNLINKED", archive.path, f"sha256={archive.digest}", f"allocated_bytes={archive.allocated_bytes}", flush=True)


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[2] not in {"true", "false"}:
        sys.exit("Expected release root and explicit boolean apply")
    execute(Path(sys.argv[1]), apply=sys.argv[2] == "true")
