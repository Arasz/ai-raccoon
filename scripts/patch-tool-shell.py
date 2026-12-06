#!/usr/bin/env python3
"""Rewrite a PackAsTool shell nupkg's DotnetToolSettings.xml to reference every
given RuntimeIdentifierPackage. The SDK emits exactly one entry (the RID it was
packed for); a multi-RID tool shell must list all of them or `dotnet tool install`
rejects every other platform. Self-gating: exits nonzero if the input shape is
unexpected or the output does not contain every requested RID.

Usage: patch-tool-shell.py [--id <package-id>] <shell.nupkg> <rid> [<rid> ...]

The shell must have been packed for <package-id> (default racmem).
"""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "src"))
from tool_shell import patch  # noqa: E402

DEFAULT_PACKAGE_ID = "racmem"


def main() -> int:
    args = sys.argv[1:]
    package_id = DEFAULT_PACKAGE_ID
    if args[:1] == ["--id"] and len(args) >= 2:
        package_id, args = args[1], args[2:]
    if len(args) < 2:
        raise SystemExit(__doc__)
    nupkg = Path(args[0])
    rids = args[1:]
    command, prefix = patch(nupkg, rids, package_id)
    print(f"patched {nupkg.name}: command={command}, prefix={prefix}, rids={rids}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
