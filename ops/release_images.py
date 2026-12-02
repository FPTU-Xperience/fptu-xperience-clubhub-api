"""Build-runner image provenance and verified installation; never build on the VPC."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
from production_services import select_services


ARCHIVE = "release-images.tar.gz"
MANIFEST = "release-images.json"
OVERRIDE = "docker-compose.override.yml"


def build_services(document):
    services = [name for name in select_services(document) if document["services"][name].get("build")]
    required = {"auth-service", "club-service", "activity-service", "admin-service", "api-gateway"}
    if not required.issubset(services) or any(not re.fullmatch(r"[a-z0-9][a-z0-9-]*", name) for name in services):
        raise ValueError("Required production application builds are missing")
    return services


def digest(path):
    value = hashlib.sha256()
    with Path(path).open("rb") as source:
        while chunk := source.read(1024 * 1024):
            value.update(chunk)
    return value.hexdigest()


def image_name(service, sha):
    if not re.fullmatch(r"[0-9a-f]{40}", sha):
        raise ValueError("Expected an immutable Git revision")
    return "fptux-api-" + service + ":" + sha


def inspect_image(name):
    return subprocess.check_output(["docker", "image", "inspect", "--format", "{{.Id}}", name], text=True).strip()


def write_manifest(document, sha, root, inspect=inspect_image):
    root = Path(root)
    images = {service: {"name": image_name(service, sha)} for service in build_services(document)}
    for row in images.values():
        row["id"] = inspect(row["name"])
        if not re.fullmatch(r"sha256:[0-9a-f]{64}", row["id"]):
            raise ValueError("An image identity is invalid")
    manifest = {"version": 1, "sha": sha, "archiveSha256": digest(root / ARCHIVE), "images": images}
    (root / MANIFEST).write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    # JSON is valid YAML and avoids introducing a parser dependency on the VPC.
    bounded_logs = {"driver": "json-file", "options": {"max-size": "10m", "max-file": "5"}}
    (root / OVERRIDE).write_text(json.dumps({"services": {name: {"image": row["name"], "logging": bounded_logs} for name, row in images.items()}}, indent=2) + "\n", encoding="utf-8")
    return manifest


def install(document, sha, root, inspect=inspect_image, load=None):
    root = Path(root)
    manifest = json.loads((root / MANIFEST).read_text(encoding="utf-8"))
    if manifest.get("version") != 1 or manifest.get("sha") != sha or set(manifest.get("images", {})) != set(build_services(document)):
        raise ValueError("Image manifest does not match the validated release and production services")
    for name, row in manifest["images"].items():
        if row.get("name") != image_name(name, sha) or not re.fullmatch(r"sha256:[0-9a-f]{64}", row.get("id", "")):
            raise ValueError("Image provenance is invalid")
        if document["services"][name].get("image") != row["name"]:
            raise ValueError("Compose does not reference the immutable release image")
    archive = root / ARCHIVE
    if archive.is_symlink():
        raise ValueError("Image archive must not be a symbolic link")
    if archive.exists():
        if digest(archive) != manifest.get("archiveSha256"):
            raise ValueError("Image transfer checksum does not match")
        if load is None:
            subprocess.run(["docker", "image", "load", "--input", str(archive)], check=True)
        else:
            load(archive)
    for row in manifest["images"].values():
        if inspect(row["name"]) != row["id"]:
            raise ValueError("Installed image identity does not match the build runner")
    # The transport archive is reproducible. The manifest and immutable images
    # remain available for a retry or rollback without retaining another tarball.
    archive.unlink(missing_ok=True)
    return len(manifest["images"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("operation", choices=["services", "manifest", "install"])
    parser.add_argument("--sha")
    args = parser.parse_args()
    config = json.load(sys.stdin)
    if args.operation == "services":
        print("\n".join(build_services(config)))
    elif args.operation == "manifest":
        result = write_manifest(config, args.sha, Path.cwd())
        print(json.dumps({"sha": result["sha"], "images": len(result["images"])}))
    else:
        print(json.dumps({"sha": args.sha, "verifiedInstalledImages": install(config, args.sha, Path.cwd())}))
