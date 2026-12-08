# File watcher — part 2 of native-memory (behavioral contract)

@bdd
Feature: File watcher

    As a coding agent
    I want to register a path and never think about syncing
    So that all changes under that path land in my memory by default

    # Benefit (ability header, confirmed 2026-08-04):
    # 1. Memory seed — a useful memory bank exists before doing anything.
    # 2. Sync is persisted and independent of agent decisions — eliminates the
    #    agent "forgetting" to update memory when a file is added or changed.
    # 3. Memory always in sync with docs — agent can ask about a new file right
    #    after it was added.

    # Baseline (confirmed in restatement, 2026-08-04):
    # - Three MCP tools: add_watch / get_watch_status / remove_watch.
    # - Backed by a persisted watches table; registrations survive restart
    #   (a restart re-watches what was registered).
    # - Re-digest calls the existing ingest path.
    # - Gap analysis (2026-08-04): watcher fires OnSourceChanged -> ingest pipeline.

    Rule: Watching is opt-in and bounded by a scope allowlist
        # 2026-08-04: watching stays disabled until explicitly enabled; watch
        # paths must be inside an allowed scope — an absolute path covers the
        # directory and all subdirectories (no "*" needed).
        Scenario: Watching is disabled until explicitly enabled
            Given the server with watching disabled
            When I call add_watch for "proj-a" on path "/repo"
            Then the tool errors with watching-disabled

        Scenario: A watch inside an allowed scope is created
            Given a scope allowlist containing "/repo"
            And watching enabled
            When I call add_watch for "proj-a" on path "/repo/docs"
            Then a watch exists for "proj-a" at "/repo/docs"

        Scenario: A watch outside the allowed scopes is rejected
            Given a scope allowlist containing "/repo"
            And watching enabled
            When I call add_watch for "proj-a" on path "/other"
            Then the tool errors with path-outside-scope

    Rule: Watch configuration is CLI-only and user-facing
        # 2026-08-04 (f): the CLI is the ONLY channel for watch config — no MCP
        # tools, no env/args, no config-file edits; commands run by the user so
        # no access-tier checks apply. Format: settings watch enable|disable {project-id|*}
        # {true|false}; settings security scope add|remove {project-id|*} {path} and
        # settings security scope list [{project-id|*}];
        # "*" matches all projects and the more specific entry wins.
        Scenario: settings watch enable returns a message to add a scope
            When the user runs settings watch enable * true
            Then the command returns a message to add at least one scope

        Scenario: The scope allowlist is managed add/remove/list
            Given a scope allowlist containing "/repo"
            When the user runs settings security scope add * /docs
            Then the allowlist contains "/repo" and "/docs"

        Scenario: A more specific project setting overrides the wildcard
            Given settings watch enable * true
            When the user runs settings watch disable proj-a false
            Then watching stays disabled for "proj-a"
            And watching stays enabled for other projects

        Scenario: settings watch concurrency sets the digest limit per project
            When the user runs settings watch concurrency proj-a 8
            Then the concurrency limit for "proj-a" is 8

        Scenario: settings watch concurrency rejects values outside 1-16
            When the user runs settings watch concurrency proj-a 20
            Then the command errors with invalid-value

        Scenario: Watch configuration survives a restart
            Given watching enabled with scope "/repo"
            When the server restarts
            Then watching is still enabled with scope "/repo"

        Scenario: watch registered lists the registrations made by add_watch
            Given a watch for "proj-a" on path "/repo"
            When the user runs watch registered
            Then the CLI output lists the registered watch for "proj-a" at "/repo"

    Rule: Watches are project-scoped
        # 2026-08-04 (f): a watch belongs to exactly one project; created only in
        # project scope, digests land in that project's bank; all three tools take
        # projectId like every memory tool; no global/workspace-scoped watches.
        Scenario: A watch created for a project digests into that project's bank
            Given a project "proj-a" and a project "proj-b"
            And a file "notes.md" under the watched path
            When I call add_watch for "proj-a" on path "/repo"
            Then a watch exists for "proj-a" at "/repo"
            And query for "proj-a" returns the file's content
            And query for "proj-b" returns nothing for it

        Scenario: Two projects watch the same path without interference
            Given a watch for "proj-a" on path "/repo"
            When I call add_watch for "proj-b" on path "/repo"
            Then both watches exist
            And a change to "/repo/file.md" is searchable in both projects' banks

        Scenario: A watch cannot be created without a project
            When I call add_watch without a project on path "/repo"
            Then the tool errors with missing-project

    Rule: Watches support both files and directories
        # 2026-08-04: add_watch accepts a single file or a directory.
        Scenario: A single file path registers a watch
            Given a file "/repo/readme.md"
            When I call add_watch for "proj-a" on path "/repo/readme.md"
            Then a watch exists for "proj-a" at "/repo/readme.md"
            And editing the file makes the new content searchable

        Scenario: A directory path registers a watch covering its subtree
            Given a directory "/repo" containing "a/b.md"
            When I call add_watch for "proj-a" on path "/repo"
            Then a watch exists for "proj-a" at "/repo"
            And editing "/repo/a/b.md" makes the new content searchable

        Scenario: A non-existent path is rejected with an error
            When I call add_watch for "proj-a" on path "/missing"
            Then the tool errors with path-not-found

    Rule: The initial scan is asynchronous
        # 2026-08-04: add returns immediately; the seed digest runs in the
        # background and status reports scanning until it completes.
        Scenario: add returns before the seed digest completes
            Given a directory "/repo" with files
            When I call add_watch for "proj-a" on path "/repo"
            Then the call returns with the watch registered
            And get_watch_status for "proj-a" shows the watch scanning

        Scenario: A large directory still returns add immediately
            Given a directory "/repo" with many files
            When I call add_watch for "proj-a" on path "/repo"
            Then the call returns without waiting for the scan to finish

        Scenario: A scan error surfaces in status after add already returned
            Given a directory "/repo" containing an unreadable file
            When I call add_watch for "proj-a" on path "/repo"
            Then the call still returns
            And get_watch_status for "proj-a" shows the scan error

    Rule: All four filesystem event types trigger processing
        # 2026-08-04: created, changed, renamed, deleted all enter the pipeline.
        Scenario: A created file is digested
            Given a watch for "proj-a" on path "/repo"
            When a new file "/repo/new.md" is created
            Then query for "proj-a" returns its content

        Scenario: A burst of mixed events collapses into one tick of processing
            Given a watch for "proj-a" on path "/repo"
            When a file receives create, change and rename events within one tick
            Then the final content is searchable for "proj-a"

        Scenario: An event outside the watch scope is ignored
            Given a watch for "proj-a" on path "/repo"
            When a file outside "/repo" changes
            Then query for "proj-a" returns nothing for it

    Rule: A watch mirrors the filesystem into memory 1:1
        # 2026-08-04: watch reflects ALL filesystem changes to memory — a delete
        # removes the file's chunks, a rename moves its identity. If mirroring is
        # not wanted, use the standard ingestion tools (ingest_file /
        # ingest_directory) instead of a watch.
        Scenario: A new file is searchable after the next tick
            Given a watch for "proj-a" on path "/repo"
            When a file is created in "/repo"
            Then it is searchable for "proj-a" within one second

        Scenario: A file modified during its own digest is picked up by the next tick
            Given a watch for "proj-a" on path "/repo"
            And a file whose digest is in flight
            When the file changes during the digest
            Then the newer content is searchable after the following tick

        Scenario: A change while the server is down is ingested on restart
            Given a watch for "proj-a" on path "/repo" with "file.md" ingested
            And "file.md" changed while the server was stopped
            When the server restarts and re-watches
            Then "file.md" is re-digested and its new content is searchable
    # 2026-08-04 (card 1): each watch keeps a last-change timestamp; on
    # restart, targets changed since it are re-ingested (catch-up).
    # 2026-09-27 (ADR-0121): a running server misses events too, so catch-up
    # compares each file's mtime and size with its own fingerprint, and runs
    # every 5 minutes and after a failed digest recovers, not only on restart.

    Rule: A delete event removes the deleted file's chunks from memory
        # 2026-08-04: file deleted on disk -> its memory entries are deleted too
        # (mirror semantics).
        Scenario: Deleting a file removes its chunks from search
            Given a watch for "proj-a" on path "/repo" with "file.md" ingested
            When "file.md" is deleted
            Then query for "proj-a" no longer returns its content

        Scenario: Deleting a file while its digest is in flight resolves deterministically
            Given a watch for "proj-a" on path "/repo"
            And "file.md" changed and queued for digest
            When "file.md" is deleted before the digest runs
            Then the file is not present in memory after the next tick

        Scenario: Deleting a never-ingested file is a silent no-op
            Given a watch for "proj-a" on path "/repo"
            When a file that was never ingested is deleted
            Then get_watch_status for "proj-a" stays healthy

    Rule: A rename event moves the file's memory to the new path
        # 2026-08-04: old path's chunks are removed, content is re-digested under
        # the new path (mirror semantics; D8 path-scoped identity).
        Scenario: Renaming a file moves its memory to the new path
            Given a watch for "proj-a" on path "/repo" with "old.md" ingested
            When "old.md" is renamed to "new.md"
            Then query for "proj-a" returns the content under "new.md"
            And nothing is returned under "old.md"

        Scenario: Renaming before the initial scan finishes resolves deterministically
            Given a watch for "proj-a" on path "/repo" that is still scanning
            When a file is renamed during the scan
            Then the content lands under the final path

        Scenario: Renaming onto an existing path resolves deterministically
            Given a watch for "proj-a" on path "/repo" with "a.md" and "b.md" ingested
            When "a.md" is renamed onto "b.md"
            Then exactly one memory entry holds that path
    # 2026-08-04 (card 2): overwrite — the incoming content wins; the
    # target's previous chunks are replaced.

    Rule: Processing ticks every 1 second
        # 2026-08-04: debounce window; pending paths are processed on a 1s interval.
        Scenario: A change is processed within one second of the tick
            Given a watch for "proj-a" on path "/repo"
            When a file changes under the watch
            Then the new content is searchable within one second

        Scenario: A change at the tick boundary is processed by the next tick
            Given a watch for "proj-a" on path "/repo"
            And a change that lands just before a tick
            When the next tick runs
            Then the new content is searchable after that tick

        Scenario: An idle tick processes nothing
            Given a watch for "proj-a" on path "/repo" with no pending changes
            When a tick runs
            Then query for "proj-a" returns the same results as before

    Rule: Per-path digests run concurrently with a configured limit, 4 by default, round-robin across watches
        # 2026-08-04: concurrent per path; global concurrency limit (default 4);
        # round-robin scheduling across watches so one watch cannot starve others.
        Scenario: Ten pending paths across three watches process four at a time
            Given watches for "proj-a", "proj-b" and "proj-c" on three directories
            And ten files changed across the three watches
            When the tick processes them
            Then all ten files are searchable in their projects

        Scenario: Exactly four pending paths saturate the limit
            Given a watch for "proj-a" on path "/repo" with four pending files
            When the tick processes them
            Then all four files are searchable

        Scenario: One watch's flood does not starve other watches
            Given a watch on a directory with many changes
            And a watch on a directory with one change
            When the tick processes
            Then the small watch's change is searchable promptly
            And the large watch's changes are searchable too

    Rule: Watching follows the design
        # Mechanics: debounce, hash-skip, initial scan, retry.
        Scenario: A metadata-only touch is skipped by hash-skip
            Given a watch for "proj-a" on path "/repo" with "file.md" ingested
            When "file.md" is touched without a content change
            Then the memory entry is unchanged

        Scenario: Repeated saves of one file produce one digest
            Given a watch for "proj-a" on path "/repo"
            When a file is saved repeatedly within one tick
            Then the final content is searchable
            And no intermediate save's content is ever searchable

        Scenario: A real content change is never skipped
            Given a watch for "proj-a" on path "/repo" with "file.md" ingested
            When "file.md" content changes
            Then the new content is searchable

    Rule: Watch operation failures never fail the MCP server
        # 2026-08-04: watcher errors are contained; a failing watch must not take
        # down the MCP server or its other tools.
        Scenario: An ingest failure for one file leaves other tools serving
            Given a watch for "proj-a" on path "/repo" where one file's digest fails
            When the tick processes it
            Then query for "proj-a" still answers
            And add_watch for "proj-b" on another path still works

        Scenario: A watcher loop exception is contained and logged
            Given a watch for "proj-a" on path "/repo"
            When the watcher loop hits an exception
            Then the MCP server keeps serving
            And get_watch_status for "proj-a" still answers

        Scenario: A watch on an inaccessible path errors without crashing the server
            Given a watch for "proj-a" on a path that becomes unreadable
            When the next tick runs
            Then the MCP server keeps serving
            And get_watch_status for "proj-a" shows the error

    Rule: Watch errors are reported through get_watch_status
        # 2026-08-04: when something fails, status returns the error.
        # Status states (card 4, confirmed; f: "stale" removed — a missed event
        # goes straight to catch-up processing on restart): scanning / healthy /
        # retrying / stopped.
        Scenario: A failed digest shows the error in status
            Given a watch for "proj-a" whose file fails to ingest
            When the failure occurs
            Then get_watch_status for "proj-a" shows the error for that watch

        Scenario: A transient error clears when the next digest succeeds
            Given a watch for "proj-a" with a failed digest
            When the next digest succeeds
            Then get_watch_status for "proj-a" no longer shows the error

        Scenario: Status still answers while a watch is erroring
            Given a watch for "proj-a" with an error
            When get_watch_status for "proj-a" is called
            Then it returns the watch states including the error

    Rule: A failing watch retries, then stops checking but keeps its status
        # 2026-08-04: retry with exponential backoff; after 5 retries the watch is
        # removed from checking but its registration/status is kept. (f: backpropagation = exponential backoff)
        # 2026-12-07 (ADR-0161): five failures of one file set that file aside instead.
        Scenario: Five consecutive failures stop checking but keep status
            Given a watch for "proj-a" whose digests fail
            When five consecutive digests fail
            Then get_watch_status for "proj-a" reports the watch as stopped
            And the watch remains registered

        Scenario: Five failures of one file set it aside and checking continues
            Given a watch for "proj-a" whose digests fail
            When one file fails five consecutive digests
            Then get_watch_status for "proj-a" lists that file as skipped with reason "failed"
            And the watch remains registered

        Scenario: A fourth failure is still retried with backoff
            Given a watch for "proj-a" with four failed digests
            When a change arrives
            Then the digest is attempted again
            And get_watch_status for "proj-a" reports the watch as retrying

        Scenario: A success on retry resets the counter and checking continues
            Given a watch for "proj-a" with a failed digest
            When the next digest succeeds
            Then get_watch_status for "proj-a" reports the watch healthy
            And later failures do not stop it prematurely

    Rule: remove_watch on a non-existent watch is a no-op
        # 2026-08-04: removing a watch that is not registered does nothing (no error).
        Scenario: Removing a never-registered path returns success without effect
            When I call remove_watch for "proj-a" on path "/never-registered"
            Then the tool returns success
            And get_watch_status for "proj-a" shows no watch for it

        Scenario: Removing an already-removed path is still a no-op
            Given a watch for "proj-a" that was already removed
            When I call remove_watch for "proj-a" on the same path
            Then the tool returns success
            And no watch exists for the path

        Scenario: A pending digest for a removed watch does not resurrect the watch
            Given a removed watch with a queued change
            When the tick runs
            Then no digest happens for that path
            And the watch stays removed

    Rule: add_watch on an already-watched path is a no-op
        # 2026-08-04: adding a watch for a path already registered does nothing (no
        # error, no duplicate watch). Scope: per (projectId, path).
        Scenario: Adding the same path twice in one project yields one watch
            When I call add_watch for "proj-a" on path "/repo" twice
            Then exactly one watch exists for "proj-a" at "/repo"

        Scenario: Re-adding with different path normalization is still a no-op
            Given a watch for "proj-a" on path "/repo"
            When I call add_watch for "proj-a" on path "/repo/"
            Then exactly one watch exists for "proj-a" at "/repo"
        # 2026-08-04 (card 3): OS-agnostic normalization — Path.GetFullPath
        # (absolute; separators and ".." resolved; trailing separator stripped);
        # case comparison follows the host OS filesystem semantics.

        Scenario: The same path in a second project creates a separate watch
            Given a watch for "proj-a" on path "/repo"
            When I call add_watch for "proj-b" on path "/repo"
            Then a second watch exists for "proj-b" at "/repo"
            And each project digests into its own bank

    Rule: The watcher mirrors regardless of access tier
        # 2026-08-04: access tiers gate DIRECT agent operations only; the watcher's
        # background mirroring (incl. delete/rename removal) always runs, whatever
        # the project's tier.
        Scenario: A delete mirror-removes chunks in a ro project
            Given a project "proj-a" with access tier ro
            And a watch for "proj-a" on path "/repo" with "file.md" ingested
            When "file.md" is deleted
            Then query for "proj-a" no longer returns its content

        Scenario: A delete mirror-removes chunks in a rw project
            Given a project "proj-a" with access tier rw
            And a watch for "proj-a" on path "/repo" with "file.md" ingested
            When "file.md" is deleted
            Then query for "proj-a" no longer returns its content

        Scenario: No tier denies or blocks the background mirror
            Given a project "proj-a" with access tier ro
            When the mirror removes chunks for a deleted file
            Then the removal succeeds without tier denial

    Rule: add_watch and remove_watch require read-write access
        # 2026-08-04: ro cannot add or remove watches; rw and full may. (f: correction
        # — watches are not in the "settings that affect other agents" category.)
        Scenario: A rw agent adds and removes watches
            Given a project "proj-a" with access tier rw
            When I call add_watch for "proj-a" on path "/repo"
            Then the watch is created
            And remove_watch for "proj-a" on path "/repo" removes it

        Scenario: A ro agent's add is rejected with an access error
            Given a project "proj-a" with access tier ro
            When I call add_watch for "proj-a" on path "/repo"
            Then the tool errors with access-denied

    Rule: get_watch_status is available to every access tier
        # 2026-08-04: status is a read-only inspection; ro may call it. (Confirmed.)
        Scenario: A ro agent reads watch status
            Given a project "proj-a" with access tier ro
            And a watch for "proj-a" on path "/repo"
            When get_watch_status for "proj-a" is called
            Then the watch states are returned

        Scenario: Status during an in-flight scan reports scanning
            Given a watch for "proj-a" on path "/repo" that is scanning
            When get_watch_status for "proj-a" is called
            Then the watch state is scanning

        Scenario: Status with no watches returns an empty list without error
            Given a project "proj-a" with no watches
            When get_watch_status for "proj-a" is called
            Then an empty list is returned without error

    Rule: A project-ids repair folds watch registrations without resurrecting the loser
        # air-merge P3+P4: the repair renames watches/watch_files/watch_digest_claims as UPDATEs
        # preserving scan_owner/lease (never DELETE+INSERT); a digest completing under a winner
        # afterwards leaves zero loser rows. The transient blank-id Ambiguous window — watches
        # already moved while a scope row still names the loser — is fail-closed by design
        # (CwdProjectIdResolverTests.AliasPair_StaysAmbiguous_NeverFolds).
        Scenario: Renaming watched projects keeps scan leases and drops the loser keys
            Given a watch for "job-search-ai-assistant" on path "/repo" with "a.md" and "b.md" ingested
            And a digest claim for "job-search-ai-assistant" at "/repo" with scan owner "scanner-1"
            And a watch for "AI-RACCOON" on path "/repo" with "c.md" ingested
            And a guid watch for "01a062f4-0000-7000-8000-000000000001" named "job-search-ai-assistant" on path "/repo/g" with "g.md" ingested
            And loser scope and config rows for "job-search-ai-assistant" and "AI-RACCOON"
            And labeled project rows for the loser ids
            When the project-ids repair folds loser ids into their winners
            Then no loser rows remain and file mirrors folded byte-identical under the winners
            And the scope and config rows moved to the winner keys
            And the "jsaa" watch keeps scan owner "scanner-1" with its lease
            And the "ai-raccoon" watch still owns "c.md"
            When "a.md" and "b.md" change
            Then query for "jsaa" returns both new contents
            # g.md's NULL-context rows fold byte-identical under the winner with the repair
            # itself (D1) — and stay searchable after a post-repair change like a.md/b.md.
            When "/repo/g/g.md" content changes
            Then "g.md" is searchable for "jsaa"
            And still no loser rows remain after post-repair edits

    Rule: Files a watch cannot index are reported as skipped, never hidden
        # 2026-10-18: a file neither corpus can take (unsupported type, binary content, or a
        # memory file that parses to nothing) is listed in get_watch_status with its reason,
        # and never keeps a real hash. Since 2.10.2 (ADR-0153) a routed file the replace skips keeps a
        # skip-marked stamp: catch-up leaves it alone until its mtime or size changes, except the
        # first catch-up after a start, which retries it so the status lists it again. The watch
        # classifies a file no corpus routes before any replace, so that file keeps no stamp at all.
        Scenario: a watched directory with an unsupported and a binary file reports them as skipped
            Given a watch for "proj-a" on path "/repo" with an unsupported file "tool.xyz" and a binary file "image.dat"
            Then get_watch_status for "proj-a" reports the watch healthy with 2 skipped files
            And the skipped files are "image.dat" as "binary" and "tool.xyz" as "unsupported-type"
            And no skipped file has a fingerprint

        Scenario: skipped files are reported again after a restart catch-up
            Given a watch for "proj-a" on path "/repo" with an unsupported file "tool.xyz" and a binary file "image.dat"
            And get_watch_status for "proj-a" reports the watch healthy with 2 skipped files
            When the server restarts and re-watches
            Then get_watch_status for "proj-a" reports the watch healthy with 2 skipped files

        Scenario: a skipped file that becomes supported is indexed and leaves the skip list
            Given a watch for "proj-a" on path "/repo" with a malformed notebook "analysis.ipynb"
            And get_watch_status for "proj-a" reports the watch healthy with 1 skipped files
            When "analysis.ipynb" is rewritten as a valid notebook
            Then the notebook's content is searchable for "proj-a"
            And get_watch_status for "proj-a" reports the watch healthy with 0 skipped files
