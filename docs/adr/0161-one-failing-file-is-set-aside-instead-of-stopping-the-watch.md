# ADR-0161: One file that fails five times is set aside instead of stopping the watch

Date: 2026-12-07

Status: Accepted for 4.0.1.

Amends: [0160](0160-a-file-that-keeps-failing-is-set-aside.md) (when a file is set aside).

## Context

ADR-0160 sets a file aside only when another file of the watch succeeded in between. In a quiet repository nothing
else succeeds. The 5-minute heal scan queues the failing file again, the fifth failure stops the watch (about 25
minutes), and a stopped watch drops every later change until a restart or a new registration. One file switched off
the whole watch.

## Decision

1. **When every failure since the last successful digest came from one file, the fifth sets that file aside** instead
   of stopping the watch. The file is marked and listed as in ADR-0160, and the watch is `healthy`.
2. **Failures from more than one file still stop the watch** after five, and so do database and timeout errors.
3. Setting a file aside ends the run of failures, so the next failing file is judged on its own.

## Consequences

- A fault that is not about the file, but reaches only one file and raises another exception type, no longer stops
  the watch. Each file it reaches is listed as `failed` and retried on change or restart.
- An unreadable file in a quiet watch is listed after five attempts and does not stop the watch.
- The run of failures lives in memory; a restart starts it again.
