# Staff deletion review for zero-item bibs

Reviewers need to identify a bib with no item rows for later staff attention while continuing to compare a pair. Issue [#185](https://github.com/clcdpc/bib-dedupe/issues/185) ends at displaying and removing that request. A flag confers no authority to change a catalog record. There is no automatic deletion, suppression, merge, notification, role, bulk operation or sign-out warning.

## Approaches

Use a dedicated application table and a small Dapper store. Only the Review and Decisions presentation paths combine flags with pair information. A new action in DecisionQueue would feed the conflict, reservation, worker and cleanup paths. A session entry would disappear on sign-out or restart. Neither alternative meets the lifecycle requirements.

## Eligibility and access

The pinned Polaris client returns an HTTP response, an exception field and a typed BibHoldingsGetResult. PAPIErrorCode is a non-nullable integer, so a missing code can look like success. Check the explicit JSON result as well as the client outcome. Require a completed HTTP 200 with no exception or application error, an explicit success code of zero, and an explicit rows array consistent with the deserialized rows. Reject ambiguous or invalid data. A successful nonempty result displays items but never qualifies. The unknown outcome is the default for samples, timeouts, failed authentication, malformed or incomplete results and absent data. Preserve Review's empty fallback on failure. Isolate each call so the opposite pane still loads.

Use the same single-bib lookup for rendering and for a fresh check on save. Never use submitted counts. Both controllers retain AuthorizedUser and POST antiforgery validation. Use the signed-in email from GetEmail and reject missing identity. Bind an eligible action to its rendered reviewer, ordered pair and target using ASP.NET Core data protection. This supports concurrent tabs despite SessionCurrentPairStore remembering only the last pair. Reject invalid IDs and mismatched context. Reuse ReviewPageService's explicit pair rules, including the reviewer's own queued decision with available catalog details or GetByBibIdsAsync scoped to that reviewer. Never select the next pair, change assignments or call Resolve. Reject new items or an unavailable lookup with a message to refresh or retry. Eligibility describes the last check at creation. Polaris can change independently afterward.

## Storage and lifecycle

In sql/BibDedupe_Initialize.sql add BibDedupe.DeletionReviewFlags only if absent. Deploy it in clcdb before starting the new app using the existing sqlcmd procedure and permissions. No new Polaris schema work. Use a primary key of UserEmail (nvarchar(256), matching DecisionQueue) and positive BibId, database creation time with offset, optional bounded title from the authorized pair and a rowversion. No foreign keys to pairs, actions, batches or catalog data. Store no MARC. Insert idempotently with a single key-range protected statement. The existing flag keeps its title, timestamp and version. Remove by reviewer, bib and rendered version so repeated or stale removal cannot erase a replacement. Require durable SQL persistence in the app. Disable flag creation in sample-only mode. Use a separate synthetic store in the loopback browser host.

Flags survive new items, catalog or pair disappearance, application restart, sign-out, and every batch outcome until the owner removes them. Different reviewers can flag the same bib independently. A separately authorized ordinary decision can still act on the same bib.

## Presentation and execution boundary

Keep each action in its pane's shared-height header alongside MARC and Items. Use a keyboard button with visible focus and a bib-specific accessible name. Post asynchronously and update just that pane's status. Preserve comparison, tabs, scroll, focus and row alignment at narrow widths and zoom. Show existing flags even when fresh eligibility has changed.

    MARC   Items (0)   [Flag for deletion review]    | MARC   Items (3)
    Deletion-review flags (1)
    Flagged for deletion review    Bib 123    Title    [Remove]

Load flags separately on Decisions, even during active batches. Reuse _BibIdLink with its plain fallback. Explain staff retention, provide independent removal feedback and keep flags outside decision table selectors and forms. The menu badge, decision summary, confirmation and snapshot count only ordinary decisions. With flags alone submission stays disabled.

SqlDecisionStore and SqlDecisionBatchTracker share a reviewer lock and reserve only nonempty DecisionQueue snapshots. DecisionSubmissionService dispatches a reserved batch to DecisionProcessingJob. ProcessDecisionBatch reads and clears DecisionQueue. Recovery and history use DecisionBatches and DecisionBatchResults. Leave these paths and valid actions unchanged. Flag writes take no queue or worker locks and invoke no catalog operations.

## Verification

Use test-first coverage for response parsing, independent failures, rendered context, authorization, changed holdings and presentation. Use isolated SQL Server for repeatable install and upgrade, competing connections, stale removal, durable ownership, mixed execution, cancellation, failure and recovery. Assert actual job, mutation, result and history counts. Extend the loopback Playwright suite with controlled holdings and synthetic submissions, check console errors, tab state, keyboard feedback and paired geometry in Chromium and Firefox at 1440, 1024, 989, 768, 390 and 320 CSS pixels, short heights, both themes and native 200% and 400% zoom. Run the full Release, MSTest, MARC, browser and formatting checks. Require an independent review of the final branch against master, including explicit confirmation of the catalog mutation boundary.
