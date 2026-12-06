"""Search modes as per-call `query` weights; a weight of 0 removes that retrieval leg.

Verified against the server: SearchQueryExtensions.IsFtsQueried / IsVectorQueried skip a leg whose
weight is 0 (docs/reference/benchmark.md records the fixture proof).
"""

from __future__ import annotations

MODES = ("keyword", "semantic", "hybrid")

_WEIGHTS = {
    "keyword": {"vectorWeight": 0},
    "semantic": {"ftsWeight": 0},
    "hybrid": {},
}


def weights_for(mode: str) -> dict:
    """The per-call weight overrides for a mode; hybrid sends none so bank defaults apply."""
    if mode not in _WEIGHTS:
        raise ValueError("unknown mode %r (choose from %s)" % (mode, ", ".join(MODES)))
    return dict(_WEIGHTS[mode])


def rotate_modes(index: int) -> tuple[str, ...]:
    """MODES rotated by the question index so no mode always queries first (access counts bump)."""
    shift = index % len(MODES)
    return MODES[shift:] + MODES[:shift]
