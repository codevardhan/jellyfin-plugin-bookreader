#!/usr/bin/env python3
"""Add one release to the plugin repository manifest.

The manifest is a catalogue, not a pointer at the latest build: Jellyfin picks the
newest entry whose ``targetAbi`` its own version satisfies. Older entries are what
let a server that cannot run the current release still install the last one it can,
and what makes a rollback possible at all.

This script therefore only ever *adds*. It will not invent a plugin entry and it
will not write anything if the existing file cannot be parsed.
"""

import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path

# Exactly the fields Jellyfin reads out of a version entry.
ENTRY_FIELDS = ("version", "changelog", "targetAbi", "sourceUrl", "checksum", "timestamp")


def four_part(value: str, label: str) -> str:
    """Reject anything System.Version cannot parse; one bad entry breaks the catalogue."""
    parts = value.split(".")
    if len(parts) != 4 or not all(p.isdigit() for p in parts):
        sys.exit(f"error: {label} must be four numeric parts, got {value!r}")
    return value


def version_key(entry: dict) -> tuple:
    return tuple(int(p) for p in entry["version"].split("."))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--guid", required=True)
    parser.add_argument("--version", required=True)
    parser.add_argument("--target-abi", required=True)
    parser.add_argument("--source-url", required=True)
    parser.add_argument("--checksum", required=True)
    parser.add_argument("--changelog", required=True)
    parser.add_argument(
        "--timestamp",
        help="Override the release timestamp; defaults to now in UTC.",
    )
    args = parser.parse_args()

    version = four_part(args.version, "--version")
    target_abi = four_part(args.target_abi, "--target-abi")

    try:
        plugins = json.loads(args.manifest.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        # Deliberately not recoverable: overwriting an unparseable manifest is how
        # the version history gets lost, which is the thing this script prevents.
        sys.exit(f"error: cannot read {args.manifest}: {error}")

    plugin = next((p for p in plugins if p.get("guid") == args.guid), None)
    if plugin is None:
        # Writing a fresh entry here would publish a catalogue the server treats as
        # a different plugin, so existing installs would never see the update.
        sys.exit(f"error: no plugin with guid {args.guid} in {args.manifest}")

    entry = {
        "version": version,
        "changelog": args.changelog,
        "targetAbi": target_abi,
        "sourceUrl": args.source_url,
        "checksum": args.checksum,
        "timestamp": args.timestamp
        or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }

    # Re-running a release job must replace its own entry rather than duplicate it.
    versions = [v for v in plugin.get("versions", []) if v.get("version") != version]
    versions.append(entry)

    # Newest first: the catalogue surfaces the first compatible entry it finds, so
    # insertion order would otherwise offer a stale build after a backport release.
    plugin["versions"] = sorted(versions, key=version_key, reverse=True)

    # ensure_ascii=False keeps the em dash in the description literal, so a release
    # does not rewrite every line of a file that is committed to the repo.
    args.manifest.write_text(
        json.dumps(plugins, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )

    print(f"added {version} (targetAbi {target_abi}); {len(plugin['versions'])} total")


if __name__ == "__main__":
    main()
