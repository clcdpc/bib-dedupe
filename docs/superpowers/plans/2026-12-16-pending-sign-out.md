# Pending decision sign-out implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal** Give staff one sign-out decision and protect browser exits while work awaits submission.

**Architecture** The menu posts directly to CheckSignOut. A single inline partial owns native protection for the menu and confirmation page. The optional external script reconciles the count.

**Tech Stack** ASP.NET Core 8 MVC, Razor, JavaScript, MSTest and Playwright.

**Spec** [Issue #187](https://github.com/clcdpc/bib-dedupe/issues/187) and the [PR #192](https://github.com/clcdpc/bib-dedupe/pull/192) simplification request. This replaces the earlier modal plan.

## Global constraints

Keep reviewer scope, reservation rules, the badge, antiforgery and ordinary form behavior. No schema changes or new dependencies. Use the existing branch, synthetic browser sessions and isolated SQL.

## Acceptance matrix

| State or action | Required behavior |
| --- | --- |
| Empty, flags only, submitted or reserved | No prompt. CheckSignOut signs out directly. Released rows count again. |
| Pending executable decisions | Show the server count and persistence message. Review decisions cancels and opens the queue. Only Sign out anyway ends the session. |
| Genuine exit | Request native confirmation after interaction. Dismissing it leaves protection active. |
| Internal link, filter, next pair, successful reload or sign-out | No duplicate prompt. Cancelled actions, other sites, new tabs and same-document fragments grant no continuing exemption. |
| Save, remove or submit | Protect from save start. Apply known results and notify tabs. Preserve protection after failure or uncertainty until a reliable count or confirmed logout. |
| Delayed, missing or interrupted synchronization | Act on the rendered count immediately, including the standalone page. Sign-out and writes stay usable even if warning initialization fails. |
| Count unavailable | Retain protection, ask before sign-out if the server cannot verify, and recover on a successful refresh. |
| Another tab changes the queue or signs out | Recheck this reviewer's count. A direct 401 clears stale protection. A later login can restore it. |

Browser support, JavaScript and user activation govern native prompts. Browsers can also prompt on reload or history navigation, or skip prompts on termination. Cross-tab reconciliation is best effort.

## Review Focus

- Close while the external script is delayed on Review, Decisions and confirmation.
- Block inline JavaScript alone and together with the external script. Both POSTs must still work.
- Lose a save response during a stale zero read. Keep protection until reconciliation.
- Cancel a navigation or decline sign-out. The next close must still warn.
- End the session in another tab while an older positive read is outstanding.

### Task 1: Simplify sign-out and native protection

**Files** Under src/Clc.BibDedupe.Web update Controllers/AccountController.cs, Views/Shared/{_Menu,_SignOutGuard,_Layout}.cshtml, Views/{Review,Home}/Index.cshtml, Views/Account/CheckSignOut.cshtml, wwwroot/css/site.css and wwwroot/js/{pending-decisions,clc-dedupe,decisions}.js. Adapt tests/Browser/warnings.cjs and tests/README.md.

**Interfaces** POST CheckSignOut returns a redirect or view. POST SignOut redirects. The owner consumes decision-start, decision-change and validated pending-count events. GET Decisions/PendingCount remains reviewer-scoped and uncached.

- [x] Reproduce the delayed close and partial startup failures with the closure probes. Adapt modal assertions to verify navigation, saved rows, keyboard access, cancellation, session status and POST counts.
- [x] Run the new cases against the old host and verify missing prompts or blocked POSTs.
- [x] Remove the AJAX sign-out paths and modal. Seed the native listener synchronously, keep one-use navigation checks and isolate supplementary reads and notifications from ordinary operations.
- [x] Run node --test tests/Browser/warnings.cjs in Chromium and Firefox against the rebuilt host. Expect all cases to pass.
- [x] Commit the implementation, coverage and revised testing instructions.

## Closure

Run the Release build, non-SQL and isolated SQL suites, MARC tests, both browser suites, adapted closure and zoom checks, syntax, formatting and git diff --check. Request one independent review limited to this matrix before pushing and updating the existing draft. Preserve Fixes #187.
