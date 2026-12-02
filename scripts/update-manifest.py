#!/usr/bin/env python3
"""Adds a release to a Jellyfin plugin repository manifest.

Reads the plugin's metadata, version and changelog from build.yaml, then creates or
updates its entry in manifest.json with a new version pointing at the release zip.
Re-running for the same version replaces that version's entry.

Usage: scripts/update-manifest.py MANIFEST BUILD_YAML SOURCE_URL MD5
"""

import json
import sys
from datetime import datetime, timezone
from pathlib import Path

import yaml


def version_key(version: str) -> tuple[int, ...]:
    return tuple(int(part) for part in version.split("."))


def main() -> None:
    manifest_path, build_path, source_url, checksum = sys.argv[1:5]
    build = yaml.safe_load(Path(build_path).read_text())
    path = Path(manifest_path)
    manifest = json.loads(path.read_text()) if path.exists() else []

    existing = next((p for p in manifest if p["guid"] == build["guid"]), None)
    plugin = {"guid": build["guid"]}
    for key in ("name", "description", "overview", "owner", "category", "imageUrl"):
        plugin[key] = build[key].strip()
    plugin["versions"] = existing["versions"] if existing else []
    manifest = [p for p in manifest if p is not existing] + [plugin]

    release = {
        "version": build["version"],
        "changelog": build["changelog"].strip(),
        "targetAbi": build["targetAbi"],
        "sourceUrl": source_url,
        "checksum": checksum,
        "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    versions = [v for v in plugin["versions"] if v["version"] != release["version"]]
    plugin["versions"] = sorted(versions + [release], key=lambda v: version_key(v["version"]), reverse=True)

    path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n")


if __name__ == "__main__":
    main()
