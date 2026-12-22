# bib-dedupe agent guidance

## Scope and implementation

Read the request, issues, approved decisions, relevant docs and source. Define changes and invariants.
For substantive or complex work, map requirements to evidence in a concise acceptance matrix.
Resolve material ambiguity and conflicts before editing, using settled decisions and conventions
where sufficient. Preserve unrelated user changes and user-visible behavior outside approved changes.

Choose the simplest coherent solution that meets the contract. Match safeguards to risk.
Avoid speculative abstractions, unnecessary infrastructure or defensive layers, and unrelated cleanup.
Fix common causes across equivalent paths in scope. Keep supplementary work independent of primary
operations. Follow surrounding C#, JavaScript, Razor and SQL conventions. Always use braces for control
flow, even for one statement. Propagate cancellation across async boundaries and distinguish it from failure.

If two consecutive correction cycles expose additional blockers in the same subsystem,
reassess the design and state ownership before another patch. Explain the recurring cause
and why the revised approach should resolve it. Prefer simplifying ownership, removing
unnecessary state or serializing competing operations. Rewrite only if warranted.

## Branches and batches

By default, fetch the remote integration branch (normally `master`) and branch from its current tip.
Never implement directly on it. Use a short-lived `codex/i<issue-number>-<short-description>`
branch with the primary issue number, or `codex/<short-description>` without an issue.
Continue corrections on the existing PR branch without renaming it.

For related issues in one PR, combine criteria and identify shared behavior. Work sequentially in
one checkout in the requested order or dependency order. Use parallel implementation agents or separate
implementation worktrees only on explicit request. Run focused checks before moving to the next issue.
Test interactions at checkpoints. Do one consolidated self-review of the full diff, fix defects and
verify the combined result. Reserve the independent closure audit for a separate review request.

Make logical commits, push and open or update the PR against the integration branch. Leave it
unmerged unless explicitly authorized. Do not deploy or publish releases during routine work.

## State and operation ownership

Define owners and lifetimes for authoritative data, local state, confirmations, operations and
recovery obligations. Keep representations of each record or operation consistent. Derive controls,
counts, warnings and feedback from authoritative state. Isolate preferences and deletion-review
flags by reviewer. Exclude flags from decision totals and batches. The queue badge includes reserved
rows, while exit warnings count only the reviewer's unsubmitted decisions.

Keep decisions tied to the selected pair and action across navigation and overlapping queue updates.
Prevent stale responses from overwriting newer state during queue synchronization. Recheck identity,
authorization, target, context and concurrency evidence before writes. Submission confirms only displayed
pairs and row versions. Async callbacks cannot extend consent. Never lose, redirect, duplicate or replay decisions silently.

Distinguish preparation, dispatch, definitive rejection, confirmed commitment and uncertainty.
Track batch reservation, Hangfire dispatch, execution claims and catalog writes separately.
A lost acknowledgment can follow a successful write. Retain recovery protections until authoritative
evidence resolves the outcome. Keep feedback and recovery instructions current. Notification and
diagnostic failures must leave committed processing outcomes intact.

## SQL, Polaris and data integrity

Follow existing Dapper and parameterized SQL patterns. Preserve the `clcdb` application context
and fully qualified Polaris references. Check schema assumptions against available authoritative
Polaris references. Prefer sargable predicates and assess large queries at catalog scale,
especially [pair generation](sql/populate_pairs.sql) and matching. Preserve matching rules
and canonical pair identity unless explicitly changed. Keep left/right action semantics intact.

Preserve transaction boundaries, reviewer isolation, queue and bib locks, claims and recovery markers.
Before writes, validate reviewer, pair, queue versions, batch and execution ownership as applicable.
Prevent stale, duplicate and conflicting work even across pairs sharing a bib. Verify actual stored
results even on partial failure or uncertainty. Preserve unrelated records, decisions and recovery evidence.

Keep [initialization](sql/BibDedupe_Initialize.sql) and upgrades rerunnable without losing data.
Check [fresh installs](README.md#installation-and-local-setup) and [upgrades](README.md#decision-batch-upgrade).
Follow [batch recovery](README.md#decision-batch-recovery). Never commit credentials, connection strings or
sensitive production data.

## Browser behavior and accessibility

For affected views, prefer native controls and semantic markup. Preserve Razor encoding and
construct runtime content with safe DOM APIs. Keep accessible names, descriptions, states
and announcements meaningful. Distinguish focus, selection, filtering and sort order.
Check keyboard navigation and visible focus in both directions. Restore focus appropriately
when controls disappear, panels change or users return. Preserve pointer and touch behavior.

Check narrow widths, enlarged text and browser zoom where relevant. Localize horizontal scrolling
to content that needs it. Keep side-by-side comparisons, item tables and synchronized scrolling usable.
Exercise delayed responses, interruptions and navigation during pending mutations.

## Regression testing and verification

Scale checks to affected behavior and risk. Test observable contracts and failure modes.
For confirmed defects, capture failing evidence before production edits where practical.
Add regression tests for the fix, equivalent paths and passing controls. Assert intermediate states
and prohibited outcomes directly. Check persistence for unintended writes. Control response order with
deterministic synchronization instead of sleeps. Match fixtures to the producer's contract unless testing
invalid input or evidence. Replace obsolete expectations after approved changes while retaining independent
safety checks. Never weaken tests to pass. Prefer meaningful assertions over test counts.

Verify the delivered revision. Reuse evidence only while its inputs and assumptions remain valid.
Distinguish fresh results, inspected prior evidence, skips and unverified claims. Never count skips as passes.

Follow [tests/README.md](tests/README.md) for setup. Run commands from the repository root.

- Run application MSTest checks with `dotnet test src/Clc.BibDedupe.sln --filter 'TestCategory!=SqlIntegration'`.
- Use the documented `TestCategory=SqlIntegration` run for queue writes, initialization, migrations,
  Hangfire processing and recovery. Automated database regressions require disposable SQL Server
  and synthetic data. Never run destructive fixtures on shared development, training or production databases.
  Mocks, SQLite and unfiltered runs skipping SQL tests cannot establish SQL Server qualification.
- Start `dotnet run --project tests/Browser` for Playwright. Use `node tests/Browser/pairs.cjs` for
  Pair List and Review and `node tests/Browser/warnings.cjs` for pending-decision warnings.
  Report automation separately from manual visual, screen-reader and native browser checks.
  Emulation cannot establish a manual pass.
- Test MARC comparison without the host using `node --test tests/Browser/marc.test.cjs`.

## Independent review and PR closure audits

A closure audit, closure review or merge-readiness review needs only a PR number. Apply this entire
procedure on every pass, including follow-ups. Ask only if an open decision materially affects the verdict.

Keep audits read-only unless explicitly authorized otherwise. Preserve the user's checkout and
unrelated work. Use a temporary worktree for isolation when needed. Keep probes and evidence outside the
repository. Do not edit tracked files, commit, push, publish GitHub feedback, close issues, merge or deploy.

### Establish the candidate and reassess the complete PR

1. Fetch the published head and current target. Record both SHAs, the merge base and the
   revision actually tested, including tested merge and relevant tree SHAs where applicable.
   Read the PR description, linked issues, approved decisions, discussion and prior findings.
   Build a PR-specific acceptance matrix. Check implementation claims against source and evidence.
2. On every pass, inspect every changed file in the full current diff against the integration
   merge base. Reassess every approved criterion. Look for missed defects even in previously
   approved portions unchanged since the last audit. Verify corrections, their interactions
   and previously passing behavior. Stay within the approved scope.
3. Trace shared callers, state ownership, equivalent operations and failure paths. Inspect test
   adequacy, fixture fidelity and weakened assertions. Exercise meaningful failures and prohibited
   outcomes according to risk. Compare material findings with the baseline to establish attribution.
4. Scale independent review to risk. For substantive audits, obtain independent review in a fresh
   context when available. Reconcile findings using evidence and disclose unavailable review capabilities.

### Qualify selectively

Verify the candidate after its last substantive production change. Where practical, finish functional
review before expensive discretionary checks. Preserve required gates. Full reassessment does not require
rerunning every suite. Reuse valid evidence, run missing or invalidated checks and investigate credible
new concerns. Documentation edits or unrelated fixture corrections alone do not invalidate unaffected
evidence or functional conclusions.

### Classify findings and report one verdict

- **Blocking** — Require fixes for substantive acceptance failures, material introduced or worsened
  regressions and significant new correctness, security or integrity defects, even if previously missed.
- **Nonblocking** — Minor defects with limited operational impact.
- **Pre-existing** — Show baseline evidence and impact. Discovery alone neither expands scope nor blocks closure.
- **Accepted limitations** — Document proportionate tradeoffs or platform constraints consistent
  with requirements. Any reduction in required behavior needs maintainer agreement.
- **Optional improvements** — Suggestions without a demonstrated requirement or material defect.

Escalate material security, data integrity, authorization, recovery or operational safety risks
for an explicit decision, even outside scope. For each substantive finding give the source
location, expected and actual behavior, supporting evidence, baseline comparison, impact, root
cause and smallest credible correction. Reproduce when practical. Conclusive source evidence suffices.

Recheck remote head and target before the verdict. Reconcile any changes to the candidate and
evidence. Report identities, the acceptance matrix with evidence, independent review conclusions,
qualification results, blockers, separate nonblocking and pre-existing findings, and limitations.

| Assessment | Ratings |
|---|---|
| Functional approval | GRANTED / WITHHELD |
| .NET qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| SQL Server qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Browser qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Manual accessibility qualification | PASS / FAIL / NOT REQUIRED / PENDING |
| Merge readiness | READY / NOT READY |

Use NOT REQUIRED only for inapplicable qualifications. Withhold functional approval for unresolved
blockers or material gaps in functional evidence. Declare READY and stop when functional approval
is granted and every required qualification passes. Otherwise report NOT READY.

When fixes are required, return one consolidated Codex task in a single uninterrupted fenced `text`
block. Name the repository and PR, preserve scope, address common causes and specify regression and
verification expectations. Direct the implementer to commit and push on the existing branch without
renaming it, update the same PR and leave it open and unmerged. Do not apply fixes in a read-only audit.

Avoid extra cycles solely to increase coverage, find unrelated baseline defects or re-establish
unaffected conclusions. Leave final merge authorization to the maintainer.
