# ADR-0157: Remove structural query scoring

**This document records a decision. It does not describe the running system.**

Date: 2026-12-06

Status: Accepted for 3.0.0.

## Context

ADR-0041 added structural scoring as a third input to the read-path warn tier. It also added a
trained model, threshold calibration, settings, CLI commands, tests, and a Python trainer. The
detector remained optional, but the full feature still required code and operator documentation.

The read-path regex guard in ADR-0040 has separate warn, refuse, and shadow behavior. Removing the
structural scorer does not require a change to that policy.

## Decision

### 1. Remove the detector and its operator surface

Delete `StructuralNoiseFeatures`, the compiled model, the calibrator, and
`StructuralQueryGuardPolicy`. Remove the structural settings keys and CLI commands. Delete the
feature-specific tests, fixtures, and `scripts/train-structural-noise-model.py`. Remove the direct
`scikit-learn` dependency because no remaining Python script imports it.

### 2. Keep the regex query guard unchanged

`QueryGuardService` evaluates only the regex `QueryGuardPolicy`. Keep its enabled and shadow
settings. Preserve its warn and refuse verdicts, including shadow mode behavior.

### 3. Leave old settings rows inert

Older banks can contain `queryGuard.structural.*` settings. Keep those rows in the settings table,
but do not interpret, write, or migrate them. Removing these rows would add a data migration with no
benefit; ignoring them preserves user data and makes the old values harmless.

### 4. Ship the removal as a breaking release

The structural CLI commands and configuration keys are removed public surfaces. Bump `VERSION` to
`3.0.0`, update the current operator documentation, and add a release changelog entry.

## Consequences

- Searches keep the existing regex warn, refuse, and shadow behavior.
- Legacy structural settings remain stored but cannot affect search results.
- The release does not change the bank schema or delete user settings.
- Python tooling no longer offers the structural model trainer.

## Alternatives considered

- Keep the feature default-off. Rejected because it retains code, configuration, tests, and a trainer for an unsupported detector.
- Delete old settings rows. Rejected because removal needs no stored data change and those rows belong to the user.