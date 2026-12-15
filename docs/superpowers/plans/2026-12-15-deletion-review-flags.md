# Deletion-review flags implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let staff flag verified zero-item bibs from Review and remove retained requests from Decisions.

**Architecture:** One typed holdings outcome feeds both display and fresh checks. A reviewer-scoped table and store remain independent of every executable queue path.

**Tech Stack:** .NET 8 MVC, Dapper, SQL Server, MSTest, Playwright.

**Spec:** [Approved design](../specs/2026-12-15-deletion-review-flags-design.md)

## Global Constraints

Use synthetic data and loopback SQL Server only. No Polaris mutations from flags, changes to batch behavior, dependency changes or #187. Paths below are relative to src/Clc.BibDedupe.Web and tests/Clc.BibDedupe.Web.Tests unless rooted at the checkout. Run MSTest with `dotnet test src/Clc.BibDedupe.sln -c Release --filter FullyQualifiedName~<name>` and the SQL setup in tests/README.md.

## Review Focus

- Missing or repeated JSON members must fail closed despite client defaults.
- Failed lookups must leave the other record usable.
- Changing tabs must preserve authorized targets without accepting swapped IDs.
- A stale remove must spare a subsequent flag.
- One wrapped status must preserve the shared MARC origin.

---

### Task 1: Authoritative holdings

- [ ] Add Services/PapiRecordLoaderTests.cs covering the response matrix and independent failures. Assert `record.Holdings == HoldingsOutcome.Empty` only for verified empty rows.
- [ ] Run PapiRecordLoaderTests and confirm missing behavior.
- [ ] In Models/RecordData.cs and Services/{IRecordLoader,PapiRecordLoader,TestFileRecordLoader}.cs expose `HoldingsOutcome CheckHoldings(int bibId)` and reuse the same read for display. Default to Unknown. Preserve nonempty rows including positive row counts.
- [ ] Rerun PapiRecordLoaderTests and commit green.

### Task 2: Storage and isolation

- [ ] Extend Services/{DecisionBatchMigrationTests,DecisionProcessingSqlIntegrationTests}.cs. Assert `flags.Count == 1` after parallel inserts, stale deletion affects zero, and empty submission schedules zero jobs. Check synthetic catalog effects, history and retained flags through concurrent, mixed, failed and recovered work.
- [ ] Run the DeletionReview SQL cases and confirm missing storage.
- [ ] Add the table in sql/BibDedupe_Initialize.sql, Models/DeletionReviewFlag.cs and Services/{IDeletionReviewFlagStore,SqlDeletionReviewFlagStore}.cs. Provide SaveAsync(email,bibId,title), GetAllAsync(email), GetFlaggedIdsAsync(email,left,right) and RemoveAsync(email,bibId,version). Document deployment in README.md.
- [ ] Rerun SQL cases and commit green.

### Task 3: Authorized Review and Decisions

- [ ] Add Services/DeletionReviewTests.cs for scoped pair access, stale eligibility, protected targets and independent flags. Assert `result == FlagResult.HasItems` when items appear. Check empty, active and mixed Decisions HTML via TestUtilities/DecisionViewRenderer.
- [ ] Run DeletionReviewTests and confirm missing behavior.
- [ ] Update Services/{IReviewPageService,ReviewPageService}.cs, Program.cs, Controllers/{ReviewController,DecisionsController}.cs, Models/{IndexViewModel,DecisionIndexViewModel}.cs and Views/Decisions/Index.cshtml. Bind each eligible action to reviewer, pair and target. Recheck access and holdings on FlagAsync, remove independently by version.
- [ ] Rerun DeletionReviewTests and commit green.

### Task 4: Review controls and end-to-end checks

- [ ] Extend tests/Browser/{Program.cs,pairs.cjs} with synthetic holdings, authorization and queue outcomes. Check tab switching, tampering, changed eligibility, keyboard, links, counts, removal and retained flags. Use `await checkGeometry(page)` on asymmetric headers before and after feedback at all specified widths.
- [ ] Run the focused Chromium cases against the loopback host and confirm missing controls.
- [ ] Add asynchronous per-pane actions in Views/Review/Index.cshtml and wwwroot/{css/clc-dedupe.css,js/clc-dedupe.js}. Keep the shared subgrid and existing decision handlers.
- [ ] Run Chromium and Firefox via `node tests/Browser/pairs.cjs`. Verify actual browser zoom and console output. Commit green.

### Task 5: Closure

- [ ] Request independent branch review including mutation isolation. Reproduce, fix and re-review introduced issues.
- [ ] Run fresh Release build, both MSTest categories, MARC and browser suites, syntax, formatting and diff checks.
- [ ] Push the requested branch, open a draft against master with Fixes #185, inspect hosted checks and leave open.
