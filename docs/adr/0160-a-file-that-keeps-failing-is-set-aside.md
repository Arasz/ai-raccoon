# ADR-0160: A watched file that keeps failing is set aside, and the tokenizer reads U+FFFE as U+FFFD

Date: 2026-12-07

Status: Accepted for 4.0.1.

Amends: [0154](0154-the-ignore-file-keeps-a-real-fingerprint-and-a-lone-surrogate-reads-as-u-fffd.md) (invalid text).

## Context

**Invalid text.** `string.Normalize` throws on U+FFFE as it does on a lone surrogate. A source file with a literal
U+FFFE failed every digest.

**Endless retry.** The retry counter belongs to a watch, not to a file. A successful digest of any other file reset
it, and the first success after a failure queued a changed-files scan, which queued the failing file again. One bad
file failed more than 80 times in three minutes, the watch showed `healthy`, and the file was in no skipped list.

## Decision

1. **Every tokenizer that normalizes text reads U+FFFE and a lone surrogate as U+FFFD** first (tokenizer.json,
   WordPiece and the local token counter).
2. **The pipeline counts failures per file.** A file is set aside at its third failure or later, when another file
   of the same watch was digested successfully since its first failure: its chunks stay as last indexed, its watch stamp
   becomes `skip:failed`, and the watch status lists it as skipped with the reason `failed`. A successful digest of
   the file clears its count.
3. **A file stamped `skip:failed` is set aside again at its first failure**, so it stays listed after a restart. If
   that one retry ends in a database or timeout error, the file is not listed until its next digest.
4. **Database and timeout errors never set a file aside.**
5. **A directory event is not a successful digest.** It does not reset the watch's retry counter, start a recovery
   scan or count against a failing file.

## Consequences

- A set-aside file is digested again when it changes, on a full scan, and once after a server start (ADR-0153).
- With no successful digest in between, nothing changes: the watch retries, `lastError` names the file, and five
  consecutive failures stop the watch. The 5-minute heal scan queues an unstamped file again, and a stopped watch
  gets no heal scan, so this ends.
- A file that cannot be read (permissions, a long lock) while others succeed is set aside too. A restart or a change
  retries it.
- The chunks stay because a wrong set-aside must not lose data; they can be older than the file on disk.
- The counts live in memory.
