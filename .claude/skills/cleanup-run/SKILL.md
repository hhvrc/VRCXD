---
name: cleanup-run
description: Run a cleanup pass over the solution (server, client, agent) - duplicated code, roundabout implementations, shared helpers, libraries that would simplify, dead code and inconsistencies - as a read-only audit the owner picks from, then refactor commits in batches, each with covering tests. Use when the owner asks for a cleanup, dedup, simplification or "tidy up" run, or says /cleanup-run.
argument-hint: "[part or area, e.g. client, server/Features/Groups; default: everything]"
---

# Cleanup run

A cleanup is a refactor, so the root `AGENTS.md` rule applies in full: nothing that changes code
may regress unnoticed. Every batch either changes the tests that pin what it touches, or names
the existing tests that reach the changed lines. When none do, write one against the old code
first, then refactor.

The run has two phases. Never let them overlap with other agents editing the same files: large
file moves while other work is in flight are rejected in `AGENTS.md`.

## 1. Audit (read-only)

Delegate it to one subagent (`general-purpose`) with the scope from the argument, or do it
yourself for a small area. The audit changes no files. Brief it to read the root and per-part
`AGENTS.md` first, because proposals must fit the decided architecture: `Features/*` folders,
thin controllers, `Result<T>`, topics, one store per topic. Proposals never touch `legacy/` or
generated code (`client/src/lib/gen`, `client/src/lib/paraglide`, EF `*.Designer.cs` and the model
snapshot). They never add a generic `IRepository<T>`, a Domain/Application/Infrastructure split
or a big-bang move.

It looks for:

1. **Duplication:** near-identical functions, components, controllers, feature classes, stores
   and Rust modules. It names the shared helper and where it lives, in the folders helpers
   already live in (check what exists before inventing a place).
2. **Roundabout code:** hand-written versions of what the framework or standard library offers
   (.NET BCL, ASP.NET Core, EF Core, Svelte 5 runes, SvelteKit, Rust std), abstractions with one
   caller, needless indirection, and dead code or unused exports and endpoints. Before calling
   an endpoint dead, check that no client, agent, MCP tool or test uses it.
3. **Libraries:** a small, well-maintained library only where it removes a meaningful amount of
   hand-written code. For each: name, version, size, maintenance, what it replaces (in lines)
   and the risk. Also list existing dependencies that could be removed. npm packages are kept
   minimal and need the owner's approval (memory: explain any new package before offering it).
   Never happy-dom or jsdom.
4. **Inconsistencies:** one concept done several ways (errors, fetching, dates, paging, settings
   persistence, logging), with one proposed way.

For each finding: `file:line` evidence, the lines it removes and adds, the risk, the tests that
cover it (checked to reach the code, not assumed) and the effort. Rank by value (lines saved and
clarity) over risk. Group the findings into batches that can each be one commit, done
independently. List the areas looked at and judged fine, one line each.

## 2. Owner picks

Bring the ranked table and the batches to the owner and ask which batches to do. Library
additions are always a separate yes or no. Do not start refactoring before the answer.

## 3. Refactor in batches

One batch at a time, one commit each:

- Before changing code, find or write the tests that pin it. A test written for the refactor
  passes on the old code first.
- Keep behaviour identical. A behaviour change found on the way is reported, not slipped in; a
  bug found on the way gets a skipped test (`[Skip("Bug: ...")]`, `test.skip`, `#[ignore]`) and
  goes into the report.
- Follow the line endings (`.cs` and the other `.gitattributes` CRLF files, LF elsewhere) and
  check with `git diff --stat` and `git ls-files --eol`.
- Run the checks of each part touched (`AGENTS.md`, Commands), including the architecture
  tests, `QueryCountTests` and `VrchatRequestBudgetTests` on the server. A refactor must not add
  a VRChat call or a SQL round trip.
- Commit as `chore(<part>): <summary>` (or `perf` when it is for speed), without a change file.
  Its body names the covering tests ("Covered by `GroupDialogTests`, `group-dialog.test.ts`").
  A new library goes in its own commit, saying why.

When several batches touch different parts, they can run as parallel subagents, each with its
own server build output (`--artifacts-path` in the scratchpad), as long as their files do not
overlap.
