# Refinement feedback — ai-raccoon integrations repo: 10 decisions

<!-- refinement-form: refinement:2026-12-06-raccoon-integrations-repo:v1 · saved 2026-12-06T00:55:05.619Z · answered 10/10 -->

## D1 — A new public repo is created as Arasz/ai-raccoon-integrations under MIT

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## D2 — Layout: two Claude plugins (skills, stats mod) plus a copied-in common/

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## D3 — Work ships in 4 phases, each its own PR, with the low-effort loop

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## D4 — Skill set: narrow skills that mirror one MCP call, plus broad delegating skills

**Verdict:** CHANGE

**Notes:**

> - I meant to have a one skill for searching and add alias for it (so for search this is a find / retrieve / etc) -> not a narrow broad skills

---

## D5 — Each skill works with MCP tools and the ai-raccoon CLI alone; bun TS scripts only add convenience

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## D6 — The agent-rules skill writes a marked, idempotent block, into .ai-badger/CLAUDE.md when that exists

**Verdict:** APPROVE

**Notes:**

> - if not - user level Claude.md

---

## D7 — ai-badger's ai-raccoon-memory skill and its memory-first gate stay untouched for now

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## D8 — The stats mod counts search, save and decision calls and shows them with a slash command

**Verdict:** APPROVE

**Notes:**

> - status line is most important

---

## D9 — pi migration moves mem-based-rag and its query-pipeline dependency here

**Verdict:** APPROVE

**Notes:**

> - we should analyze, refactor and convert whole men-based-rag to so it will be used by Claude and PI

---

## D10 — Codex gets a README stub only

**Verdict:** APPROVE

**Notes:**

_(none)_

---

## Not answered

_(none — every item has a verdict)_

<!-- end refinement feedback -->