# Fix plan: review findings on `17583a32` (ADR-0156 log sink)

Task `air-fix-log-sink-review-findings`, loop low. One finding per commit, failing test first.
Evidence grades: **run** = reproduced, **read** = from source only (the test must reproduce it first).

| # | Finding | Evidence | Fix | Failing test first |
|---|---------|----------|-----|--------------------|
| 1 | Admission shed in `SqliteLogStore.SaveBatchAsync` deletes without roll-up (ADR-0156 (f)) | read | One shed operation in `LogRetentionService` (roll up, then delete), used by reaper and admission, in the first chunk's transaction | `max-rows=10`, 10 live rows, save 10: `log_aggregates` counts sum to 10 |
| 2 | `log_entries.project_id` never written | read | Provider takes the bank's canonical project id from an in-process activity property, on `Activity.Current` or its parents | Warning inside a `ToolExecutionActivity` for `p1`: the entry has `p1` |
| 3 | `--log-level` filters the bank sink | run (standalone factory) | `AddFilter<BankLogLoggerProvider>(null, Warning)` in `HostLogging` | Host logging with level `Critical`, quiet and loud: a Warning reaches `LogBuffer` |
| 4 | Pump-cap drops are reported only on write failure or shutdown | read | Each flush pass records `logs.dropped` when `DroppedCount` grew | Overfill, flush to a working store: one `logs.dropped` equal to the drops; a second pass adds none |
| 5 | Redaction code duplicated in store and CLI | read | One pure `SecretRedaction` helper in `Infrastructure/Observability` | Helper tests (marker, longest value first, null and empty) |
| 6 | Warnings logged while other hosted services stop are lost and not counted | read | Register the metrics and log flushers first: hosted services stop in reverse order, so both drain last (replaces the `StoppedAsync` shape after plan review) | On the built server host the first two hosted services are `MetricsFlusher`, `LogFlusher` |
| 7 | `logs dump --since 1000000d` throws a raw `DateTime` error | run | Out-of-range span returns the option's usage message | Exit `InvalidValue`, message names `--since` |
| 8 | `logs prune` on a corrupt bank prints the bare SQLite error | run | Route SQLite error 26 from every prune step to `ReportUnreadableBankAsync` | Garbage bank file: stderr says it is not a readable SQLite database |
| 9 | Event "log_entries held N rows" gets the deleted count | read | Pass `MaxRows + OverflowRows` | Captured event reports the held count, not the deleted count |

Not in scope: a `settings logs` CLI verb (documented absence).

No new ADR: each fix restores behaviour ADR-0156 or the how-to already states; ADR-0156 gets a short amendment.
Release: `2.11.2` (owner decision), after #977 merged as `2.11.1`.

Order is serial (shared files: 1 and 5 share `SqliteLogStore`; 4 and 6 share `LogFlusher`; 5, 7 and 8 share `LogCommands`).
