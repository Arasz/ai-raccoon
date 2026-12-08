#!/usr/bin/env python3
"""Verifies the packed global tool ships the bundled ONNX model + vocab, byte-verified against the pinned SHA-256 (FR-NM-3; see docs/work/records/wip/features-native-memory/native-memory.feature). Port of verify-tool-package.sh."""

import shutil
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "src"))

from package_verify import DEFAULT_PACKAGE_ID, detect_rid, pack_and_verify, verify_command_stamp  # noqa: E402

REPO_ROOT = Path(__file__).resolve().parent.parent
CSPROJ = REPO_ROOT / "src" / "AiRaccoon" / "AiRaccoon.csproj"


def main(argv):
    """Usage: verify-tool-package.py [--id <package-id>] | --stamp <rid-nupkg> <command>  (default id racmem)."""
    if argv[:1] == ["--stamp"] and len(argv) == 3:
        return verify_command_stamp(argv[1], argv[2])
    package_id = argv[1] if argv[:1] == ["--id"] and len(argv) == 2 else DEFAULT_PACKAGE_ID
    rid = detect_rid()
    tmp_dir = tempfile.mkdtemp(prefix="%s-verify-pkg." % package_id)
    try:
        return pack_and_verify(CSPROJ, rid, tmp_dir, package_id)
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
