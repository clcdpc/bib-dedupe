# .NET 10 migration implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Move the application and both test projects to .NET 10 LTS without changing staff workflows or deployment layout.

**Architecture:** Retarget the existing MVC and VSTest projects together. Preserve the identity pipeline, configuration order, SQL boundaries and stored job contracts.

**Tech Stack:** ASP.NET Core 10, Identity.Web 4.x, Hangfire 1.8.x, SQL Server 2022, MSTest 4.5.3, Playwright.

**Spec:** Maintainer request “bib-dedupe — Migrate to .NET 10” and AGENTS.md.

## Global constraints

Use the latest stable .NET 10 SDK. Keep VSTest. No application schema changes, live services, deployment, warning suppression or merge.

## Review focus

- Expired AJAX pending counts return an uncached 401.
- Account switching retains the Entra selection prompt.
- Null and empty settings preserve authorization and cleanup behavior.
- Existing batch IDs, claims and job arguments survive worker replacement.
- IIS subpaths retain links, assets and antiforgery posts.

## Acceptance matrix

| Contract | Evidence |
| --- | --- |
| Runtime and packages | Fresh restore, Release builds, package audit and process versions |
| Identity and configuration | Binding comparisons, account and authorization tests, published host checks |
| Decisions and persistence | Disposable SQL Server, installer comparison and job contract review |
| Staff workflows | Non-SQL suite, both browser suites in both engines and MARC tests |
| Deployment | Published layout, startup, prerequisites, rollback and production checklist |

### Task 1: Migrate and verify the release

**Files:** `src/Clc.BibDedupe.Web/Clc.BibDedupe.Web.csproj`, `tests/Clc.BibDedupe.Web.Tests/Clc.BibDedupe.Web.Tests.csproj`, `tests/Browser/Browser.csproj`, web `dotnet-tools.json`, `README.md` and `tests/README.md`.

**Interfaces:** Keep configuration keys, authentication schemes, worker signatures, schema and serializer settings unchanged.

- [x] Record baseline Release warnings, reproduce the .NET 10-only testhost failure and compare package graphs.
- [x] Review Microsoft compatibility notes and Hangfire installers. Retarget to `net10.0`, align supported packages and remove the unused EF tool.
- [x] Compare missing, null and empty settings. Reproduce any behavioral regression in a focused test before correcting it.
- [x] Run `dotnet restore --force --no-http-cache` and `dotnet build -c Release --no-restore` on the solution and Browser. Expect no new warnings.
- [x] Run `dotnet test src/Clc.BibDedupe.sln -c Release --no-build` with each SQL category filter in tests/README.md. Expect no failures or skips with disposable SQL.
- [x] Run `node tests/Browser/pairs.cjs` and `node tests/Browser/warnings.cjs` in Chromium and Firefox and `node --test tests/Browser/marc.test.cjs`. Expect all applicable tests to pass.
- [x] Publish Release to scratch, check login, static assets, pending count and antiforgery on loopback. Reserve real Entra, IIS and external services for deployment checks.
- [x] Document package choices, rollout and rollback. Check transitive audits, formatting, syntax and `git diff --check`, then commit.

## Final review

Request one independent review from the fetched master through the verified commit. Resolve material findings and rerun affected checks. Push the task branch, open a draft PR to master and compare the published SHA.
