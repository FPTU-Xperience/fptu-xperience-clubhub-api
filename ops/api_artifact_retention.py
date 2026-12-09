"""Apply a reviewed, one-rollback retention plan to owned API build artifacts only."""

from dataclasses import dataclass
from decimal import Decimal
import hashlib
import json
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys

from observe_orphan_api_images import (
    IMAGE_ID, INTENDED, PINNED, REFERENCE, REPO_DIGEST, canonical_repository,
    compose_references, image_details, lines, retained_manifest,
)


CURRENT = "3a4b47f864426afe66f95dce3ee6883ce073b65d"
# Successful production install/start/verify job 145767050531.
ROLLBACK = "7739078140e92fbcd57e1248525eb62706a50fa8"
KEEP = {CURRENT, ROLLBACK, INTENDED}
RETIRED = {
    "3e05f12d61c1b751332663c5815a4e8601705fca",
    "6fbf87457d20808f956780c0619a153066e352b0",
    "43794d3334342eaad3271d9f4c86f829c16383e6",
    "8a059644194e25a09acf4dfbd773320092fac263",
    "8d6db561c40b08e01b918fd7a8c850913d182a1f",
}
LEGACY = {
    "fptux-clubhub-api-" + tag.split(":")[0].removeprefix("fptux-api-") + ":latest"
    for tag in PINNED
} | {
    "clubreporthub-admin:f342cb743f65568bd5622633c946c2c8b3c5bed8",
    "clubreporthub-club:f342cb743f65568bd5622633c946c2c8b3c5bed8",
    "clubreporthub-admin:4e47f00d7d14381e1a38c7cddca53c46c04eb312",
    "clubreporthub-activity:4fb09d2a76a4dd1a2180e3ec67ac59ea9874f5e1",
    "clubreporthub-admin:4bf58ba18ab36889b72e03575ec76f70527b0e89",
}
OWNED_TAGS = LEGACY | {
    f"{tag.split(':')[0]}:{sha}" for sha in RETIRED for tag in PINNED
}
GENERATED = {"release-images.json", "docker-compose.override.yml", "release-images.tar.gz"}
DATA_EXTENSIONS = {".bak", ".trn", ".mdf", ".ldf", ".db", ".sqlite", ".sqlite3", ".log", ".gdmp", ".dump", ".zip", ".gz"}
DATA_DIRECTORIES = {"uploads", "attachments", "logarchives", "backups", "volumes", "sqlserver_data", "mongo_data", "redis_data"}
GIT_FILE = re.compile(
    r"(?:HEAD|config|description|shallow|packed-refs|FETCH_HEAD|ORIG_HEAD|index"
    r"|info/exclude|hooks/[a-z-]+\.sample"
    r"|objects/[0-9a-f]{2}/[0-9a-f]{38}|objects/pack/pack-[0-9a-f]{40}\.(?:pack|idx|rev)"
    r"|(?:logs/)?refs/(?:heads|remotes|tags)/[A-Za-z0-9._/-]+|logs/HEAD)"
)


def canonical_ref(ref):
    if "@" in ref:
        name, digest = ref.rsplit("@", 1)
        return canonical_repository(name) + "@" + digest
    if IMAGE_ID.fullmatch(ref):
        return ref
    if ":" not in ref.rsplit("/", 1)[-1]:
        ref += ":latest"
    return canonical_repository(ref)


def mounted_paths():
    for line in Path("/proc/self/mountinfo").read_text().splitlines():
        encoded = line.split()[4]
        decoded = re.sub(r"\\([0-7]{3})", lambda match: chr(int(match.group(1), 8)), encoded)
        yield Path(decoded)


def file_signature(info):
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns, info.st_nlink)


def digest_file(path, kind):
    before = path.lstat()
    if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1:
        raise ValueError("nonregular or multiply linked artifact")
    digest = hashlib.sha1() if kind == "git" else hashlib.sha256()
    if kind == "git":
        digest.update(f"blob {before.st_size}\0".encode())
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    if file_signature(before) != file_signature(path.lstat()):
        raise ValueError("artifact changed while checking content")
    blocks = getattr(before, "st_blocks", None)
    return digest.hexdigest(), before.st_size if blocks is None else blocks * 512


def generated_artifacts(folder, manifest_refs):
    validated = {}
    for name in sorted(GENERATED):
        path = folder / name
        if not path.exists() and not path.is_symlink():
            continue
        if name == "release-images.json":
            validated[name] = digest_file(path, "sha256")[0]
        elif name == "docker-compose.override.yml":
            digest, _ = digest_file(path, "sha256")
            if path.stat().st_size > 1024 * 1024:
                raise ValueError("generated override size unexpected")
            overrides = json.loads(path.read_text()).get("services")
            if not isinstance(overrides, dict) or set(overrides) != set(manifest_refs) or any(
                not isinstance(value, dict)
                or set(value) - {"image", "logging"}
                or value.get("image") != manifest_refs[service]
                for service, value in overrides.items()
            ):
                raise ValueError("generated override contains unexpected services or mounts")
            validated[name] = digest
        else:
            digest, _ = digest_file(path, "sha256")
            manifest = json.loads((folder / "release-images.json").read_text())
            if digest != manifest.get("archiveSha256"):
                raise ValueError("generated image transport checksum does not match")
            validated[name] = digest
    return validated


def release_tree(folder, source_tree, bind_sources, host_mounts):
    if folder.resolve(strict=True) != folder or folder.is_symlink() or not folder.is_dir():
        raise ValueError("unexpected retired release path")
    if any(folder == mount or folder in mount.parents for mount in host_mounts):
        raise ValueError("host mount under retired release")
    if any(folder == source or folder in source.parents or source in folder.parents for source in bind_sources):
        raise ValueError("container bind source overlaps retired release")
    manifest_refs, _ = retained_manifest(folder)
    generated = generated_artifacts(folder, manifest_refs)
    git_metadata = folder / ".git"
    if git_metadata.exists():
        if git_metadata.is_symlink() or not git_metadata.is_dir():
            raise ValueError("unexpected Git metadata path")
        git_head = subprocess.run(
            ["git", "-C", str(folder), "rev-parse", "--verify", "HEAD"], text=True, capture_output=True, check=False,
        )
        if git_head.returncode or git_head.stdout.strip() != folder.name:
            raise ValueError("copied Git metadata does not match the approved release SHA")

    fingerprints = {}
    allocated = 0
    for path in sorted(folder.rglob("*")):
        relative = path.relative_to(folder)
        info = path.lstat()
        if any(part.lower() in DATA_DIRECTORIES for part in relative.parts):
            raise ValueError(f"data directory in retired release: {relative.as_posix()}")
        if stat.S_ISDIR(info.st_mode):
            continue
        name = relative.as_posix()
        if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
            raise ValueError(f"unexpected link or special file in {name}")
        if name in generated:
            digest, size = digest_file(path, "sha256")
            if digest != generated[name]:
                raise ValueError("generated artifact changed")
        elif relative.parts[0] == ".git" and GIT_FILE.fullmatch(name.removeprefix(".git/")):
            digest, size = digest_file(path, "sha256")
        elif path.suffix.lower() in DATA_EXTENSIONS or name not in source_tree:
            raise ValueError(f"unexpected or data-like file in retired release: {name}")
        else:
            digest, size = digest_file(path, "git")
            if digest != source_tree[name]:
                raise ValueError(f"retired source differs from Git: {name}")
        fingerprints[name] = (digest, file_signature(info))
        allocated += size
    root_info = folder.lstat()
    return {
        "path": str(folder),
        "inode": root_info.st_ino,
        "device": root_info.st_dev,
        "files": len(fingerprints),
        "allocatedBytes": allocated,
        "treeSha256": fingerprint(fingerprints),
    }


def fingerprint(payload):
    return hashlib.sha256(json.dumps(payload, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


@dataclass
class Protection:
    refs: set
    ids: set
    binds: set
    safe_summary: dict


def verify_root(root):
    releases = root / "releases"
    if root.resolve(strict=True) != root or releases.resolve(strict=True) != releases or not releases.is_dir():
        raise ValueError("release root must be exact and non-symlinked")
    links = {}
    for name in ("current", "previous"):
        link = root / name
        if not link.exists() and not link.is_symlink():
            links[name] = None
            continue
        if not link.is_symlink():
            raise ValueError("unexpected release reference")
        destination = link.resolve(strict=True)
        if destination.parent != releases:
            raise ValueError("release reference points beyond the release root")
        links[name] = destination.name
    if links["current"] != CURRENT or links["previous"] not in (None, ROLLBACK):
        raise ValueError("active or rollback selection changed")
    return releases, links


def local_image_index():
    result = {}
    for row in lines("image", "ls", "--all", "--no-trunc", "--digests", "--format", "{{.Repository}}|{{.Tag}}|{{.Digest}}|{{.ID}}"):
        repo, tag, digest, image_id = row.split("|")
        if not IMAGE_ID.fullmatch(image_id):
            raise ValueError("invalid full ID in Docker image inventory")
        result[image_id] = image_id
        for ref in (f"{repo}:{tag}" if tag != "<none>" else "", f"{repo}@{digest}" if digest != "<none>" else ""):
            if repo == "<none>" or not ref:
                continue
            if not REFERENCE.fullmatch(ref):
                raise ValueError("invalid repository reference in Docker inventory")
            normalized = canonical_ref(ref)
            if normalized in result and result[normalized] != image_id:
                raise ValueError("conflicting local image references")
            result[normalized] = image_id
    if not result:
        raise ValueError("production image inventory unexpectedly empty")
    return result


def manifest_id_by_tag(folder):
    manifest_refs, manifest_ids = retained_manifest(folder)
    rows = json.loads((folder / "release-images.json").read_text())["images"]
    image_ids = {tag: rows[service]["id"] for service, tag in manifest_refs.items()}
    if set(image_ids.values()) != manifest_ids:
        raise ValueError("release manifest changed while reading image IDs")
    return manifest_refs, image_ids


def protection(root):
    releases, link_targets = verify_root(root)
    local = local_image_index()
    ids = set()
    refs = set()
    manifest_audit = {}
    for sha in sorted(KEEP):
        refs.update(f"{tag.split(':')[0]}:{sha}" for tag in PINNED)
        folder = releases / sha
        if sha == INTENDED and not folder.exists() and not folder.is_symlink():
            continue
        if folder.resolve(strict=True) != folder or not folder.is_dir():
            raise ValueError("kept release path is incomplete")
        manifest_refs, manifest_ids = manifest_id_by_tag(folder)
        config = compose_references(folder, required=True, diagnostics=False)
        if len(manifest_refs) != len(PINNED) or any(config.get(name) != value for name, value in manifest_refs.items()):
            raise ValueError("kept Compose and complete immutable manifest do not match")
        if sha != INTENDED and any(local.get(canonical_ref(tag)) != identity for tag, identity in manifest_ids.items()):
            raise ValueError("current or rollback image storage does not match its manifest")
        refs.update(manifest_refs.values())
        refs.update(config.values())
        ids.update(manifest_ids.values())
        manifest_audit[sha] = {"manifest": manifest_refs, "ids": manifest_ids, "compose": config}
    root_refs = compose_references(root, required=False, diagnostics=False)
    refs.update(root_refs.values() if root_refs else ())

    containers = lines("ps", "-aq", "--no-trunc")
    if not containers:
        raise ValueError("production container list is unexpectedly empty")
    bindings = set()
    records = lines(
        "inspect", "--format",
        '{{.Id}}|{{.Image}}|{{.Config.Image}}|{{json .Mounts}}|{{index .Config.Labels "com.docker.compose.project.working_dir"}}',
        *containers,
    )
    container_audit = []
    for row in records:
        container_id, image_id, ref, mounts, project = row.split("|")
        if container_id not in containers or not IMAGE_ID.fullmatch(image_id) or not REFERENCE.fullmatch(ref):
            raise ValueError("invalid production container metadata")
        container_audit.append((container_id, image_id, ref))
        ids.add(image_id)
        refs.add(ref)
        for mount in json.loads(mounts):
            if mount.get("Type") == "bind":
                source = Path(mount["Source"])
                if not source.is_absolute():
                    raise ValueError("invalid Docker bind source")
                bindings.add(source.resolve())
        if project and project != "<no value>":
            directory = Path(project)
            if not directory.is_absolute():
                raise ValueError("invalid Docker project directory")
            bindings.add(directory.resolve())
    if set(row[0] for row in container_audit) != set(containers):
        raise ValueError("all production containers could not be inspected")

    resolutions = {ref: local.get(canonical_ref(ref)) for ref in sorted(refs)}
    ids.update(image for image in resolutions.values() if image is not None)

    return Protection(
        {canonical_ref(ref) for ref in refs}, ids, bindings,
        {
            "links": link_targets, "keptReleases": manifest_audit, "rootCompose": root_refs,
            "containers": sorted(container_audit), "bindSources": sorted(map(str, bindings)),
            "protectedImages": resolutions,
        },
    )


def image_effects(releases, protected, tags=OWNED_TAGS):
    effects = {}
    skipped = {}
    retired_ids = {}
    for sha in sorted({tag.rsplit(":", 1)[1] for tag in tags}.intersection(RETIRED)):
        folder = releases / sha
        if folder.is_dir() and not folder.is_symlink():
            _, retired_ids[sha] = manifest_id_by_tag(folder)
    for tag in sorted(tags):
        if tag not in OWNED_TAGS:
            raise ValueError("unapproved tag in retention plan")
        info = image_details(tag)
        if info is None:
            continue
        image_id, aliases, digests = info
        repo, suffix = tag.rsplit(":", 1)
        if image_id in protected.ids or canonical_ref(tag) in protected.refs:
            skipped[tag] = "protected image ID or exact tag"
            continue
        if aliases != [tag]:
            skipped[tag] = "another image tag exists"
            continue
        if any(
            not (match := REPO_DIGEST.fullmatch(digest))
            or canonical_repository(match.group(1)) != repo
            or match.group(2) != image_id
            or canonical_ref(digest) in protected.refs
            for digest in digests
        ):
            skipped[tag] = "other repository digest or protected digest"
            continue
        if suffix in RETIRED and retired_ids.get(suffix, {}).get(tag) != image_id:
            skipped[tag] = "retired image provenance not established"
            continue
        effects[tag] = {"id": image_id, "digests": sorted(digests)}
    return effects, skipped


def reported_image_nonshared(tags):
    sizes = {}
    units = {"B": 1, "KB": 1000, "MB": 1000**2, "GB": 1000**3, "TB": 1000**4}
    size_pattern = re.compile(r"([0-9]+(?:\.[0-9]+)?)\s*([kKMGT]?B)\s+\d+\s*$")
    for row in lines("system", "df", "-v"):
        parts = row.split()
        if len(parts) < 7 or (tag := f"{parts[0]}:{parts[1]}") not in tags:
            continue
        if match := size_pattern.search(row):
            number, unit = match.groups()
            rounding_unit = Decimal(10) ** -len(number.partition(".")[2])
            sizes[tag] = max(0, int((Decimal(number) - rounding_unit) * units[unit.upper()]))
    return sizes


def create_plan(root, source_trees):
    releases, _ = verify_root(root)
    protected = protection(root)
    images, skipped_images = image_effects(releases, protected)
    mounts = set(mounted_paths())
    directories = {}
    skipped = {}
    for sha in sorted(RETIRED):
        folder = releases / sha
        if not folder.exists() and not folder.is_symlink():
            continue
        if sha not in source_trees:
            skipped[sha] = "source tree proof unavailable"
            continue
        try:
            directories[sha] = release_tree(folder, source_trees[sha], protected.binds, mounts)
        except (KeyError, OSError, ValueError) as error:
            skipped[sha] = str(error)
    plan = {
        "keep": sorted(KEEP), "protectedAuditSha256": fingerprint(protected.safe_summary),
        "images": images, "releaseDirectories": directories,
    }
    return plan, protected, skipped_images, skipped


def remove_image(tag):
    if tag not in OWNED_TAGS:
        raise ValueError("tag outside own API retention allowlist")
    return lines("image", "rm", "--no-prune", tag)


def execute(root, source_trees, apply=False, approved_plan=""):
    plan, before, skipped_images, skipped_dirs = create_plan(root, source_trees)
    checksum = fingerprint(plan)
    print("API_ARTIFACT_PROTECTED_BEFORE", json.dumps(before.safe_summary, sort_keys=True), flush=True)
    print("API_ARTIFACT_SKIPPED", json.dumps({"images": skipped_images, "releaseDirectories": skipped_dirs}, sort_keys=True), flush=True)
    print("API_ARTIFACT_PLAN", json.dumps(plan, sort_keys=True), flush=True)
    print("API_ARTIFACT_PLAN_SHA256", checksum, flush=True)
    sizes = reported_image_nonshared(plan["images"])
    print("API_ARTIFACT_NONSHARED_IMAGE_ESTIMATE", len(sizes), sum(sizes.values()), flush=True)
    if not apply:
        return
    if approved_plan != checksum:
        raise ValueError("approved plan checksum does not match fresh production evidence")
    if not shutil.rmtree.avoids_symlink_attacks:
        raise ValueError("fd-based directory deletion unavailable")

    def fresh_protection():
        fresh = protection(root)
        if fresh.safe_summary != before.safe_summary:
            raise ValueError("protected deployment references changed")
        return fresh

    try:
        for tag, expected in sorted(plan["images"].items()):
            protected = fresh_protection()
            releases, _ = verify_root(root)
            latest, _ = image_effects(releases, protected, tags={tag})
            if latest.get(tag) != expected:
                raise ValueError(f"planned image changed: {tag}")
            for row in remove_image(tag):
                print("API_ARTIFACT_DOCKER", row, flush=True)
            if image_details(tag) is not None:
                raise ValueError(f"planned image tag still exists: {tag}")
            print("API_ARTIFACT_IMAGE_REMOVED", tag, expected["id"], flush=True)

        for sha, approved in sorted(plan["releaseDirectories"].items()):
            current = fresh_protection()
            releases, _ = verify_root(root)
            if sha not in RETIRED:
                raise ValueError("release directory outside the exact retirement allowlist")
            folder = releases / sha
            verified = release_tree(folder, source_trees[sha], current.binds, set(mounted_paths()))
            if verified != approved:
                raise ValueError(f"planned release directory changed: {sha}")
            shutil.rmtree(folder)
            if folder.exists() or folder.is_symlink():
                raise ValueError(f"planned release directory still exists: {sha}")
            print("API_ARTIFACT_RELEASE_REMOVED", sha, approved["allocatedBytes"], flush=True)
    finally:
        after = fresh_protection()
        print("API_ARTIFACT_PROTECTED_AFTER", json.dumps(after.safe_summary, sort_keys=True), flush=True)
        print("API_ARTIFACT_PROTECTED_UNCHANGED", flush=True)


if __name__ == "__main__":
    if len(sys.argv) != 4 or sys.argv[2] not in {"true", "false"}:
        sys.exit("Expected release root, boolean apply, and optional reviewed plan checksum")
    execute(Path(sys.argv[1]), PROVEN_SOURCE_TREES, apply=sys.argv[2] == "true", approved_plan=sys.argv[3])
