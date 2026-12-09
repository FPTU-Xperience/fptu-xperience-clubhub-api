"""Guard and optionally unlink the ten pinned image tags of one retired release."""

import json
from dataclasses import dataclass
from decimal import Decimal
from pathlib import Path
import re
import subprocess
import sys


OLD = "1daaeac978e32f4ddb47a9a16fae1c33f1453774"
INTENDED = "225e1f5e89c38766848de1c03a4fc5ee51fe84e4"
PINNED = {
    f"fptux-api-activity-service:{OLD}": "sha256:c58034ed9e7b081bc586b8dffdee4a3fe04f21f941e32fae910f72c34f8ace52",
    f"fptux-api-admin-service:{OLD}": "sha256:a9e2107eed3df9cdf323b46cf55e7fb4d034c9d3620163d130491e042e1714be",
    f"fptux-api-api-gateway:{OLD}": "sha256:0043b543825abb7f8de90f89829f29a164210d3b759c94a0564087bb25abd557",
    f"fptux-api-auth-service:{OLD}": "sha256:db72ab3179eb5d4841c481af002bf1168de549ae86c0c427f3501c189239085b",
    f"fptux-api-club-service:{OLD}": "sha256:a44456bc2f933d945a3a16e5eafd479504c73d58308d09cfbc1bb3d59d48791b",
    f"fptux-api-export-service:{OLD}": "sha256:953a3e64dfc90edab4493089e42fc5d35e5eb996d1fe3f2192b27fb3a061fcc0",
    f"fptux-api-finance-service:{OLD}": "sha256:bf4829c81bba7972e2ddbc813b1de802606b3062b9e09264ea8057f465237f47",
    f"fptux-api-kpi-grpc-service:{OLD}": "sha256:5731ced03457bdd3079c6ab7f3e8148e703eb029dc1db875fab6568b9ffbb636",
    f"fptux-api-notification-service:{OLD}": "sha256:dd30260c51cc6a24be79e3fa26e9d1102df525ebb937354d232d5b6762562e7d",
    f"fptux-api-report-service:{OLD}": "sha256:6032310c0d5c477c1a2f8d964d1bb4a941f24c893dd2ec8cd09d65da46c5ebd0",
}
IMAGE_ID = re.compile(r"sha256:[0-9a-f]{64}")
REVISION = re.compile(r"[0-9a-f]{40}")
REFERENCE = re.compile(r"[A-Za-z0-9._/:@-]+")
REPO_DIGEST = re.compile(r"([A-Za-z0-9._/:/-]+)@(sha256:[0-9a-f]{64})")


def canonical_repository(name):
    for prefix in ("docker.io/library/", "index.docker.io/library/"):
        if name.startswith(prefix):
            return name[len(prefix):]
    return name


def docker(*args):
    return subprocess.run(["docker", *args], text=True, capture_output=True, check=False)


def lines(*args):
    result = docker(*args)
    if result.returncode:
        raise ValueError(f"Docker {args[0]} metadata request failed")
    return result.stdout.splitlines()


def image_details(tag):
    inspected = docker("image", "inspect", "--format", "{{json .Id}}|{{json .RepoTags}}|{{json .RepoDigests}}", tag)
    if inspected.returncode:
        if "No such image" in inspected.stderr:
            return None
        raise ValueError(f"Could not verify image {tag}")
    records = inspected.stdout.splitlines()
    if len(records) != 1:
        raise ValueError(f"Unexpected image inspection response: {tag}")
    image_id, tags, digests = map(json.loads, records[0].split("|"))
    if not IMAGE_ID.fullmatch(image_id):
        raise ValueError(f"Image ID is missing: {tag}")
    return image_id, tags or [], digests or []


def verified_candidate(tag):
    if tag not in PINNED:
        raise ValueError(f"Tag outside the pinned group: {tag}")
    details = image_details(tag)
    if details is None:
        return None
    image_id, aliases, digests = details
    if image_id != PINNED[tag]:
        raise ValueError(f"Changed full image ID for {tag}")
    if aliases != [tag]:
        raise ValueError(f"Image has an outside alias or a missing exact tag: {tag}")
    repo = tag.rsplit(":", 1)[0]
    if len(digests) != 1:
        raise ValueError(f"Unexpected digest count for {tag}")
    match = REPO_DIGEST.fullmatch(digests[0])
    if not match or canonical_repository(match.group(1)) != repo or match.group(2) != image_id:
        raise ValueError(f"Unexpected repository digest for {tag}")
    return image_id, digests[0]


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


def compose_error_lines(stderr):
    # Compose may quote interpolated values in errors. Share only messages with safe structure.
    required = re.compile(
        r"(?:error while interpolating [A-Za-z0-9_.\[\]-]+: )?"
        r"required variable [A-Z_][A-Z0-9_]* is missing a value"
    )
    validation = re.compile(
        r"validating [A-Za-z0-9_./-]+: [A-Za-z0-9_.\[\]-]+ "
        r"(?:must be (?:a mapping|a string|a boolean|an integer)|is required)"
    )
    flag = re.compile(r"unknown flag: --[a-z-]+")
    static_prefix_patterns = (required, validation, flag)
    for line in stderr.splitlines():
        for pattern in static_prefix_patterns:
            if match := pattern.match(line.strip()):
                yield match.group(0)
                break


def compose_references(folder, required, diagnostics=True):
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
    default = docker(*args, "config", "--images") if diagnostics else None
    if default is not None and default.returncode:
        diagnostics = list(compose_error_lines(default.stderr))
        print(
            "COMPOSE_DEFAULT_ERROR", folder.name, f"exit={default.returncode}",
            json.dumps(diagnostics) if diagnostics else "unrecognized_diagnostic_text_omitted",
            flush=True,
        )

    result = docker(*args, "config", "--no-interpolate", "--format", "json")
    if result.returncode:
        diagnostics = list(compose_error_lines(result.stderr))
        print(
            "COMPOSE_LITERAL_MODEL_ERROR", folder.name, f"exit={result.returncode}",
            json.dumps(diagnostics) if diagnostics else "unrecognized_diagnostic_text_omitted",
            flush=True,
        )
        result = docker(*args, "config", "--no-interpolate", "--no-normalize", "--format", "json")
        if result.returncode:
            diagnostics = list(compose_error_lines(result.stderr))
            print(
                "COMPOSE_LITERAL_RAW_MODEL_ERROR", folder.name, f"exit={result.returncode}",
                json.dumps(diagnostics) if diagnostics else "unrecognized_diagnostic_text_omitted",
                flush=True,
            )
            raise ValueError("Literal Compose model unavailable")
    document = json.loads(result.stdout)
    services = document.get("services")
    if not isinstance(services, dict) or not services:
        raise ValueError("Literal Compose model did not contain services")
    by_service = {}
    for name, service in services.items():
        if not isinstance(service, dict):
            raise ValueError("Invalid literal Compose service")
        image = service.get("image")
        if image is None and service.get("build"):
            # The same project name is specified for this query and the deployment.
            image = f"fptux-clubhub-api-{name}"
        if not isinstance(image, str) or not REFERENCE.fullmatch(image):
            raise ValueError(f"Unresolved image field for Compose service {name}")
        by_service[name] = image
    if default is not None and default.returncode == 0:
        actual_refs = set(default.stdout.splitlines())
        if not actual_refs.issubset(set(by_service.values())):
            raise ValueError("Literal and resolved Compose image fields disagree")
    if diagnostics:
        print("COMPOSE_LITERAL_IMAGES", folder.name, json.dumps(by_service, sort_keys=True), flush=True)
    return by_service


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
    refs, ids = {}, set()
    for service, image in document["images"].items():
        if not isinstance(image, dict) or image.get("name") != f"fptux-api-{service}:{folder.name}":
            raise ValueError("Manifest image name does not match the retained release")
        image_id = image.get("id")
        if not isinstance(image_id, str) or not IMAGE_ID.fullmatch(image_id):
            raise ValueError("Manifest image ID is missing")
        refs[service] = image["name"]
        ids.add(image_id)
    return refs, ids


@dataclass
class Protection:
    refs: set
    ids: set
    audit: dict

    def require_unreferenced(self, tag, candidate):
        image_id, digest = candidate
        digest_alias = canonical_repository(digest)
        if tag in self.refs or image_id in self.ids or digest_alias in {canonical_repository(ref) for ref in self.refs}:
            raise ValueError(f"Container or retained release protects {tag}")


def read_protection(root, diagnostics=True):
    releases = root / "releases"
    if root.resolve(strict=True) != root or releases.resolve(strict=True) != releases or not releases.is_dir():
        raise ValueError("Release root must be real and absolute")

    blockers = []
    protected_refs = {f"{tag.rsplit(':', 1)[0]}:{INTENDED}" for tag in PINNED}
    protected_ids = set()
    container_audit = []
    release_links = {}
    retained_audit = {}
    container_ids = lines("ps", "-aq", "--no-trunc")
    if not container_ids:
        blockers.append("The production daemon reported no containers")
    if container_ids:
        images = lines("inspect", "--format", "{{.Id}}|{{.Image}}|{{.Config.Image}}", *container_ids)
        if len(images) != len(container_ids):
            blockers.append("Could not verify every container image ID")
        for entry in images:
            fields = entry.split("|")
            if len(fields) != 3:
                blockers.append("Unrecognized container inspection record")
                continue
            container, image, ref = fields
            if not IMAGE_ID.fullmatch(image) or not REFERENCE.fullmatch(ref) or not re.fullmatch(r"[0-9a-f]{64}", container):
                blockers.append("Could not verify every container image ID and reference")
                continue
            container_audit.append((container, image, ref))
            protected_ids.add(image)
            protected_refs.add(ref)
    if {row[0] for row in container_audit} != set(container_ids):
        blockers.append("Inspected container IDs differ from the full container listing")

    for name in ("current", "previous"):
        link = root / name
        if not link.exists() and not link.is_symlink():
            if name == "current":
                blockers.append("Current release link is missing")
            release_links[name] = None
            continue
        if not link.is_symlink() or not link.exists():
            blockers.append(f"Unexpected {name} release reference")
            continue
        destination = link.resolve()
        if destination.parent != releases or not destination.is_dir() or not REVISION.fullmatch(destination.name):
            blockers.append(f"Unexpected {name} release target")
        release_links[name] = destination.name
        if destination.name == OLD:
            blockers.append(f"Candidate release is {name}")
    if (releases / OLD).exists() or (releases / OLD).is_symlink():
        blockers.append("Candidate release path exists")
    for folder in sorted(releases.iterdir()):
        if folder.is_symlink() or not folder.is_dir() or not REVISION.fullmatch(folder.name):
            blockers.append(f"Unrecognized retained release path {folder.name}")
            continue
        manifest_refs = {}
        manifest_ids = set()
        try:
            manifest_refs, manifest_ids = retained_manifest(folder)
            protected_refs.update(manifest_refs.values())
            protected_ids.update(manifest_ids)
        except (OSError, ValueError) as error:
            blockers.append(f"{folder.name}: {error}")
        try:
            refs = compose_references(folder, required=True, diagnostics=diagnostics)
            protected_refs.update(refs.values())
            if any(refs.get(service) != image for service, image in manifest_refs.items()):
                blockers.append(f"{folder.name}: Compose override does not pin all manifest image fields")
            retained_audit[folder.name] = {
                "manifest": manifest_refs, "imageIds": sorted(manifest_ids), "compose": refs,
            }
        except (OSError, ValueError) as error:
            blockers.append(f"{folder.name}: {error}")

    try:
        root_refs = compose_references(root, required=False, diagnostics=diagnostics)
        protected_refs.update(root_refs.values() if root_refs else ())
    except (OSError, ValueError) as error:
        blockers.append(f"root Compose: {error}")
        root_refs = {}

    resolved_refs = {}
    for ref in sorted(protected_refs):
        # A Compose reference may use another spelling of the same local image ID.
        resolved = docker("image", "inspect", "--format", "{{.Id}}", ref)
        if not resolved.returncode:
            identity = resolved.stdout.strip()
            if IMAGE_ID.fullmatch(identity):
                protected_ids.add(identity)
                resolved_refs[ref] = identity
            else:
                blockers.append("A retained image reference resolved to an invalid ID")
        elif "No such image" in resolved.stderr:
            resolved_refs[ref] = None
        else:
            blockers.append(f"Protected image reference lookup failed: {ref}")

    local_ids = set(lines("image", "ls", "--all", "--no-trunc", "--format", "{{.ID}}"))
    if not local_ids or not all(IMAGE_ID.fullmatch(identity) for identity in local_ids):
        blockers.append("Could not verify local image ID presence")
    if blockers:
        raise ValueError("; ".join(blockers))
    audit = {
        "containers": sorted(container_audit),
        "releaseLinks": release_links,
        "retainedReleases": retained_audit,
        "rootCompose": root_refs,
        "protectedResolution": resolved_refs,
        "protectedLocalIds": sorted(local_ids.intersection(protected_ids)),
    }
    return Protection(protected_refs, protected_ids, audit)


def remove_exact_tag(tag):
    if tag not in PINNED:
        raise ValueError(f"Refusing a Docker removal outside the exact tag allowlist: {tag}")
    return lines("image", "rm", "--no-prune", tag)


def execute(root, apply=False):
    protection = read_protection(root)
    candidates = {}
    for tag in sorted(PINNED):
        detail = verified_candidate(tag)
        if detail is None:
            print("TARGET_ALREADY_ABSENT", tag, flush=True)
            continue
        protection.require_unreferenced(tag, detail)
        candidates[tag] = detail
        print("VERIFIED_TARGET", tag, *detail, flush=True)

    estimates = reported_unique_sizes()
    estimate = sum(estimates.get(tag, 0) for tag in candidates)
    print(
        "GROUP_REPORTED_NONSHARED_LOWER_ESTIMATE", estimate, "bytes",
        f"images_with_measurements={sum(tag in estimates for tag in candidates)}",
        "individual_nonshared_layers_only", flush=True,
    )
    print("PROTECTED_IMAGE_AUDIT_BEFORE", json.dumps(protection.audit, sort_keys=True), flush=True)
    print("ORPHAN_IMAGE_PLAN all_guards_pass", f"apply={apply}", f"present={len(candidates)}", flush=True)
    if not apply:
        return
    try:
        for tag in sorted(candidates):
            fresh = read_protection(root, diagnostics=False)
            if fresh.audit != protection.audit:
                raise ValueError("Protected image audit changed before removal")
            detail = verified_candidate(tag)
            if detail is None:
                print("TARGET_ALREADY_ABSENT", tag, flush=True)
                continue
            fresh.require_unreferenced(tag, detail)
            for line in remove_exact_tag(tag):
                print("DOCKER_REMOVE_OUTPUT", line, flush=True)
            if verified_candidate(tag) is not None:
                raise ValueError(f"Tag still exists after removal: {tag}")
            print("EXACT_TAG_REMOVED", tag, detail[0], flush=True)
    finally:
        after = read_protection(root)
        print("PROTECTED_IMAGE_AUDIT_AFTER", json.dumps(after.audit, sort_keys=True), flush=True)
        if after.audit != protection.audit:
            raise ValueError("Protected image audit changed after removal attempt")
        print("PROTECTED_IMAGE_AUDIT_UNCHANGED", flush=True)


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[2] not in {"true", "false"}:
        sys.exit("Expected release root and explicit boolean apply")
    execute(Path(sys.argv[1]), apply=sys.argv[2] == "true")
