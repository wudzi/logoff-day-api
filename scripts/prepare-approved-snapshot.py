#!/usr/bin/env python3
"""Sign the exact staged snapshot bytes after reviewing the matching review file."""

import argparse
import base64
import hashlib
import json
import re
import subprocess
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("review", type=Path)
    parser.add_argument("draft", type=Path)
    parser.add_argument("signing_key", type=Path, help="Existing Logoff Day P-256 private key")
    parser.add_argument("output", type=Path, help="New directory for the signed snapshot and pointer")
    parser.add_argument("--current", type=Path, help="Exact copy of the currently approved financial snapshot, if published")
    args = parser.parse_args()

    review = json.loads(args.review.read_bytes())
    draft = args.draft.read_bytes()
    snapshot = json.loads(draft)
    version = snapshot.get("version")
    revision = snapshot.get("revision")
    if (len(draft) > 128 * 1024 or review.get("candidateSchemaVersion") != 2
            or review.get("requiresReview") is not True or snapshot.get("schemaVersion") != 2
            or type(revision) is not int or revision < 2
            or not isinstance(version, str) or not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", version)
            or not snapshot.get("financialRules")
            or hashlib.sha256(draft).hexdigest() != review.get("snapshotSha256")
            or snapshot != review.get("snapshot")):
        parser.error("The draft is invalid or differs from the reviewed snapshot.")
    if args.current:
        current = json.loads(args.current.read_bytes())
        if current.get("schemaVersion") != 2 or current.get("version") != review.get("approvedVersion") \
                or revision != current.get("revision", 0) + 1:
            parser.error("This draft is stale or does not advance the approved revision by one.")
    elif revision != 2 or review.get("approvedVersion") != "uk-financial-2026-12-v1":
        parser.error("Supply --current for an update to an already published snapshot.")

    signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(args.signing_key)],
                               input=draft, check=True, capture_output=True).stdout
    path = f"snapshots/{version}.json"
    args.output.mkdir()
    (args.output / "snapshots").mkdir()
    (args.output / path).write_bytes(draft)
    (args.output / "current.json").write_text(
        json.dumps({"snapshot": path, "signature": base64.b64encode(signature).decode("ascii")}) + "\n")


if __name__ == "__main__":
    main()
