# Pending decision warnings implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal** Warn on departure only while the reviewer has decisions awaiting submission.

**Architecture** Read the executable count from the reviewer’s store. Share one client between Review and the standard layout, and retain the existing sign-out form.

**Tech Stack** ASP.NET Core 8 MVC, SQL Server, Bootstrap, JavaScript, MSTest and Playwright.

**Spec** [Issue #187](https://github.com/clcdpc/bib-dedupe/issues/187)

## Global Constraints

Keep badge totals, antiforgery, reservation and recovery, flags, Polaris and protected external links intact.
Use synthetic browser sessions and isolated SQL databases. No schema or dependency changes.

## Review Focus

- A reserved queue still has rows and must stop warning until released.
- Two reviewers in one sample session need distinct counts.
- A late zero must never overwrite a more recent save.
- A cancelled click or failed POST must leave the next exit protected.
- A resource under the same origin may belong to another application.

### Task 1: Count only unsubmitted decisions

**Files** Under src/Clc.BibDedupe.Web change Services/{IDecisionStore,SqlDecisionStore,SessionDecisionStore}.cs and Controllers/DecisionsController.cs.
Test under tests/Clc.BibDedupe.Web.Tests in Services/{SessionDecisionStoreTests,DecisionProcessingSqlIntegrationTests}.cs and Controllers/DecisionsControllerTests.cs.

**Interfaces** Add Task<int> CountPendingAsync(string userId) and GET Decisions/PendingCount returning { count }.

- [ ] Test reviewer isolation, 0/1/2 counts, flags, active reservation, release, completion and authenticated lookup.
- [ ] Run dotnet test src/Clc.BibDedupe.sln -c Release --filter PendingCount and observe missing count or incorrect results.
- [ ] Exclude queues with an active batch using the tracker predicate, scope session keys and return only the authenticated count with no-store.
- [ ] Repeat with isolated SQL and the non-SQL suite. Expect all to pass.
- [ ] Commit the store, endpoint and tests.

### Task 2: Protect genuine exits and confirm sign-out

**Files** Add tests/Browser/warnings.cjs, adapt tests/Browser/Program.cs and document checks in tests/README.md.
Under src/Clc.BibDedupe.Web change Views/Shared/{_Layout,_Menu}.cshtml, Views/{Review,Pairs,Decisions}/Index.cshtml and wwwroot/js/{site,pairs,clc-dedupe,decisions}.js. Add wwwroot/js/pending-decisions.js.

**Interfaces** Consume CountPendingAsync and Decisions/PendingCount. Expose pendingDecisions.changed() and pendingDecisions.navigate(url) for existing scripts.

- [ ] Exercise native dialogs after user input, sign-out POST and cancellation, internal routes under /library, external links, stale and failed responses, cross-tab changes, flags, failed mutations and layout in Playwright.
- [ ] Run node tests/Browser/warnings.cjs against the loopback host and observe missing dialogs and synchronization.
- [ ] Render the count and a scrollable Bootstrap dialog. Refresh on sign-out, lifecycle events and queue invalidation, discard outdated responses and explain failed checks.
- [ ] Attach beforeunload only for positive counts. Consume a single navigation exemption for explicit same-tab application actions. Restore protection after cancellation.
- [ ] Repeat with Chromium and Firefox and expect no unexpected dialogs or console errors.
- [ ] Commit client, views, host, coverage and browser limitations.

## Closure

Run independent review against origin/master, Release build, both MSTest categories, MARC matching, full browser suites, native zoom, syntax, formatting and git diff --check. Push the branch and open a draft PR for master.
