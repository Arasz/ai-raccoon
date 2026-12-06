"""Which command the scripts call: `racmem`, or `ai-raccoon` when only the old tool is on PATH."""

import shutil
from typing import Callable, Optional

PRIMARY_NAME = "racmem"
LEGACY_NAME = "ai-raccoon"


def resolve_binary(which: Callable[[str], Optional[str]] = shutil.which) -> str:
    """The first installed tool's path (racmem before ai-raccoon), else the bare name racmem."""
    return which(PRIMARY_NAME) or which(LEGACY_NAME) or PRIMARY_NAME


DEFAULT_BINARY = resolve_binary()
