"""Read-only protection and space estimates for one exact historical API image group."""

import json
from decimal import Decimal
from pathlib import Path
import re
import subprocess
import sys


OLD = "1daaeac978e32f4ddb47a9a16fae1c33f1453774"
INTENDED = "225e1f5e89c38766848de1c03a4fc5ee51fe84e4"
EXPECTED_PREFIXES = {
    "report-service": "6032310c0d5c",
    "notification-service": "dd30260c51cc",
    "kpi-grpc-service": "5731ced03457",
    "finance-service": "bf4829c81bba",
    "export-service": "953a3e64dfc9",
    "club-service": "a44456bc2f93",
    "auth-service": "db72ab3179eb",
    "api-gateway": "0043b543825a",
    "admin-service": "a9e2107eed3d",
    "activity-service": "c58034ed9e7b",
}
IMAGE_ID = re.compile(r"sha256:[0-9a-f]{64}")
REVISION = re.compile(r"[0-9a-f]{40}")
REFERENCE = re.compile(r"[A-Za-z0-9._/:@-]+")


def docker(*args):
    return subprocess.run(["docker", *args], text=True, capture_output=True, check=False)


def lines(*args):
    result = docker(*args)
    if result.returncode:
        raise ValueError(f"Docker {args[0]} metadata request failed")
    return result.stdout.splitlines()


def image_details(tag):
    records = lines("image", "inspect", "--format", "{{json .Id}}|{{json .RepoTags}}|{{json .RepoDigests}}", tag)
    if len(records) != 1:
        raise ValueError(f"Unexpected image inspection response: {tag}")
    image_id, tags, digests = map(json.loads, records[0].split("|"))
    if not IMAGE_ID.fullmatch(image_id):
        raise ValueError(f"Image ID is missing: {tag}")
    return image_id, tags or [], digests or []


def reported_unique_sizes():
    output = lines("system", "df", "-v")
    units = {"B": 1, "KB": 1000, "MB": 1000**2, "GB": 1000**3, "TB": 1000**4}
    pattern = re.compile(r"([0-9]+(?:\.[0-9]+)?)\s*([kKMGT]?B)\s+\d+\s*$")
    result = {}
    for line in output:
        parts = line.split()
        if len(parts) < 7 or not parts[0].startswith("fptux-api-") or parts[1] != OLD:
            continue
        match = pattern.search(line)
        if match:
            number, unit = match.groups()
            precision = Decimal(10) ** -len(number.partition(".")[2])
            lower = max(0, int((Decimal(number) - precision) * units[unit.upper()]))
            result[parts[0] + ":" + parts[1]] = lower
    return result


def compose_references(folder, required):
    bases = [folder / name for name in ("docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml")]
    overrides = [
        folder / name for name in ("docker-compose.override.yml", "docker-compose.override.yaml", "compose.override.yml", "compose.override.yaml")
    ]
    existing_bases = [path for path in bases if path.exists() or path.is_symlink()]
    existing_overrides = [path for path in overrides if path.exists() or path.is_symlink()]
    if not required and not existing_bases and not existing_overrides:
        return []
    if len(existing_bases) != 1 or len(existing_overrides) > 1:
        raise ValueError("Compose base or override is missing or ambiguous")
    args = ["compose", "--project-directory", str(folder), "--project-name", "fptux-clubhub-api"]
    for path in existing_bases + existing_overrides:
        if path.is_symlink() or not path.is_file():
            raise ValueError("Compose path is not a regular file")
        args.extend(("-f", str(path)))
    references = lines(*args, "config", "--images")
    if not references or not all(REFERENCE.fullmatch(name) for name in references):
        raise ValueError("Compose image references are missing or invalid")
    return references


def retained_manifest(folder):
    path = folder / "release-images.json"
    if path.is_symlink() or not path.is_file() or path.stat().st_size > 1024 * 1024:
        raise ValueError("Release image manifest is missing or invalid")
    document = json.loads(path.read_text(encoding="utf-8"))
    if (
        not isinstance(document, dict)
        or type(document.get("version")) is not int
        or document["version"] != 1
        or document.get("sha") != folder.name
        or not isinstance(document.get("images"), dict)
        or not document["images"]
    ):
        raise ValueError("Release image provenance is incomplete")
    refs, ids = set(), set()
    for service, image in document["images"].items():
        if not isinstance(image, dict) or image.get("name") != f"fptux-api-{service}:{folder.name}":
            raise ValueError("Manifest image name does not match the retained release")
        image_id = image.get("id")
        if not isinstance(image_id, str) or not IMAGE_ID.fullmatch(image_id):
            raise ValueError("Manifest image ID is missing")
        refs.add(image["name"])
        ids.add(image_id)
    return refs, ids


def observe(root):
    releases = root / "releases"
    if root.resolve(strict=True) != root or releases.resolve(strict=True) != releases or not releases.is_dir():
        raise ValueError("Release root must be real and absolute")

    blockers = []
    estimates = reported_unique_sizes()
    candidates = {}
    for service, expected_id in sorted(EXPECTED_PREFIXES.items()):
        tag = f"fptux-api-{service}:{OLD}"
        try:
            image_id, aliases, digests = image_details(tag)
        except ValueError as error:
            blockers.append(str(error))
            continue
        candidates[tag] = image_id
        print("CANDIDATE_IMAGE", tag, image_id, f"individual_unique_lower_display_bytes={estimates.get(tag, 'unavailable')}", flush=True)
        if not image_id.startswith("sha256:" + expected_id):
            blockers.append(f"Observed image ID changed for {tag}")
        if aliases != [tag] or digests:
            blockers.append(f"Other tags or repository digests exist for {tag}")
    if len(set(candidates.values())) != len(EXPECTED_PREFIXES):
        blockers.append("The ten expected full image IDs are not distinct and complete")

    protected_refs = {f"fptux-api-{service}:{INTENDED}" for service in EXPECTED_PREFIXES}
    protected_ids = set()
    container_ids = lines("ps", "-aq")
    if container_ids:
        images = lines("inspect", "--format", "{{.Image}}", *container_ids)
        if len(images) != len(container_ids) or not all(IMAGE_ID.fullmatch(item) for item in images):
            blockers.append("Could not verify every container image ID")
        protected_ids.update(images)
    print("CONTAINER_IMAGES_CHECKED", len(container_ids), len(protected_ids), flush=True)

    for name in ("current", "previous"):
        link = root / name
        if not link.exists() and not link.is_symlink():
            if name == "current":
                blockers.append("Current release link is missing")
            print("RELEASE_REFERENCE", name, "absent", flush=True)
            continue
        if not link.is_symlink() or not link.exists():
            blockers.append(f"Unexpected {name} release reference")
            continue
        destination = link.resolve()
        if destination.parent != releases or not destination.is_dir() or not REVISION.fullmatch(destination.name):
            blockers.append(f"Unexpected {name} release target")
        print("RELEASE_REFERENCE", name, destination.name, flush=True)
        if destination.name == OLD:
            blockers.append(f"Candidate release is {name}")
    if (releases / OLD).exists() or (releases / OLD).is_symlink():
        blockers.append("Candidate release path exists")
    print("INTENDED_RELEASE_PROTECTED", INTENDED, f"retained_dir={(releases / INTENDED).is_dir()}", flush=True)

    for folder in sorted(releases.iterdir()):
        if folder.is_symlink() or not folder.is_dir() or not REVISION.fullmatch(folder.name):
            blockers.append(f"Unrecognized retained release path {folder.name}")
            continue
        try:
            refs, ids = retained_manifest(folder)
            protected_refs.update(refs)
            protected_ids.update(ids)
            print("RETAINED_MANIFEST", folder.name, len(ids), flush=True)
        except (OSError, ValueError) as error:
            blockers.append(f"{folder.name}: {error}")
        try:
            refs = compose_references(folder, required=True)
            protected_refs.update(refs)
            print("RETAINED_COMPOSE", folder.name, len(refs), flush=True)
        except (OSError, ValueError) as error:
            blockers.append(f"{folder.name}: {error}")

    try:
        refs = compose_references(root, required=False)
        protected_refs.update(refs)
        print("ROOT_COMPOSE", "absent" if not refs else str(len(refs)), flush=True)
    except (OSError, ValueError) as error:
        blockers.append(f"root Compose: {error}")

    for ref in sorted(protected_refs):
        # A Compose reference may use another spelling of the same local image ID.
        resolved = docker("image", "inspect", "--format", "{{.Id}}", ref)
        if not resolved.returncode:
            identity = resolved.stdout.strip()
            if IMAGE_ID.fullmatch(identity):
                protected_ids.add(identity)
            else:
                blockers.append("A retained image reference resolved to an invalid ID")

    for tag, image_id in candidates.items():
        if tag in protected_refs or image_id in protected_ids:
            blockers.append(f"Container or retained release protects {tag}")
    estimate = sum(estimates.get(tag, 0) for tag in candidates)
    print(
        "GROUP_REPORTED_NONSHARED_LOWER_ESTIMATE", estimate, "bytes",
        f"images_with_measurements={sum(tag in estimates for tag in candidates)}",
        "individual_nonshared_layers_only", flush=True,
    )
    for reason in blockers:
        print("PLAN_BLOCKED", reason, flush=True)
    print("READ_ONLY_RESULT", "blocked" if blockers else "all_guards_pass", flush=True)
    return bool(blockers)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("Expected release root")
    sys.exit(int(observe(Path(sys.argv[1]))))
