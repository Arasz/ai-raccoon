# ADR-0157: Error log project membership is encoded, not comma-delimited

Date: 2026-12-06

Status: Draft

## Context

`log_entries.project_id` currently stores the multi-project tool's IDs as comma-joined text. The `logs dump --project-id` filter splits that text by comma boundaries. This makes a legacy scalar ID such as `a,b` indistinguishable from two IDs, `a` and `b`. A requested ID with a comma can also match more than one adjacent member.

The filter also compares the caller's spelling directly with the stored text. It therefore misses GUIDs that need canonical lowercase D-form and aliases that the bank already maps to a canonical ID.

## Decision

Keep the existing `log_entries.project_id` column and its single-writer path. Encode project membership as a JSON string array of individually folded IDs, whether a call names one project or several. Query the array with exact text equality.

The error log version was not deployed and has no existing rows, so no compatibility path is needed for old log values. Fold the requested ID through the alias map loaded from the bank, after the log schema version check. Keep metric and span projections unchanged.

## Alternatives considered

**Keep comma-delimited membership.** Rejected because a comma in an ID cannot be distinguished from a separator, and substring boundaries can match multiple neighboring IDs.

**Reject requested IDs that contain commas.** Rejected because comma-containing project IDs are valid data and must remain searchable as one ID.

**Add a membership table or column.** Rejected because it requires a schema migration and more log-writer work when a JSON array in the existing column can preserve membership without changing the table shape.

## Consequences

Log rows support exact matching, including IDs that contain commas. The read-only dump loads the bank's alias map and does not modify the bank.

Confirm the behavior with CLI integration tests for encoded members, comma-containing IDs, adjacent-member exclusion, GUID normalization and aliases. Confirm writer output with a `ToolTelemetry.RecordAsync` call and `BankLogLoggerProvider`.