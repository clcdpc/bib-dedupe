# CLC Bib Dedupe

CLC Bib Dedupe is an ASP.NET Core web application for reviewing likely duplicate bibliographic records and recording deduplication decisions. It presents candidate record pairs, allows staff to select actions (for example, keep left/right, not duplicate, or skip), and tracks decision processing history.

## What the application does

- Loads candidate duplicate record pairs from SQL Server (or local test data when a DB is not configured).
- Displays side-by-side bibliographic records for manual review.
- Lets authenticated/authorized users submit dedupe decisions.
- Stores decisions and batch processing metadata in SQL Server.
- Runs background processing/cleanup jobs with Hangfire.

## Tech stack

- .NET 10 LTS (ASP.NET Core MVC)
- SQL Server (application data + Hangfire storage in persistent mode)
- Microsoft Identity (Azure AD / Entra ID sign-in)
- Hangfire (background jobs)

## Prerequisites

Install these before setting up your own environment:

1. **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** (current servicing release)
2. **SQL Server** instance (local, containerized, or hosted)
3. **Azure AD / Entra ID app registration** for OpenID Connect login
4. (Optional) **Polaris PAPI credentials** to load live MARC data

## Installation and local setup

### 1) Clone and enter the repository

```powershell
git clone <your-repo-url>
Set-Location bib-dedupe
```

### 2) Create application configuration

The app reads custom settings from `src/Clc.BibDedupe.Web/Config/settings.json`.

Create this from the provided template:

```powershell
Copy-Item src/Clc.BibDedupe.Web/Config/settings.json.template src/Clc.BibDedupe.Web/Config/settings.json
```

Then edit `settings.json` with your values:

- `AzureAd`: Tenant/client settings for authentication.
- `ConnectionStrings.BibDedupeDb`: SQL Server connection string for the app's main data access and Hangfire persistence.
- `PairAssignmentCleanup.MinimumAssignmentAge`: Age threshold for cleaning stale assignments.
- `AuthorizedUsers`: Optional list of allowed user emails (if omitted/empty, SQL-based auth service is used).
- `LeapBibLinkFormat` formats Bib links on the Pair List, Review and Decisions pages. Use
  `{0}` or `{bibId}` for the ID, or omit the placeholder to append the ID. Leave the setting
  blank to display plain text. Absolute and network-path URLs keep their destination.
  A leading `/` targets the website root. Relative paths such as `bib/{0}` and `~/bib/{0}`
  start at the application base, so an IIS application at `/library` links to `/library/bib/1`
  for ID 1. The browser resolves dot segments from that base. Query-only and fragment-only
  templates target the application's canonical `/Pairs` path without current page filters.
- `Papi`: Polaris API credentials/settings (optional; if missing, app falls back to bundled XML test records).

### 3) Assign user permissions
The application uses Polaris Permission Groups to control access. Access is granted by the group name so the groups don't need any Polaris Permissions assigned.

* BibDedupe.Administrator
* BibDedupe.Access

These are essentially equivalent at this point, but this will likely be fleshed out more in the future.

### 4) Initialize the database schema

Run the initialization script against your SQL Server database. Follow the decision batch deployment procedure below when upgrading an existing installation.

```powershell
# Example using sqlcmd
sqlcmd -b -S <server> -i sql/BibDedupe_Initialize.sql
```

This script creates the `clcdb` database if needed, switches context to `clcdb`, and then creates/updates the `BibDedupe` schema, tables, constraints, and indexes in an idempotent way.

### 5) Populate candidate pairs

Use `sql/populate_pairs.sql` to generate duplicate candidate pairs from Polaris bibliographic tables.

### 6) Restore dependencies and run

```powershell
dotnet restore src/Clc.BibDedupe.sln
dotnet run --project src/Clc.BibDedupe.Web/Clc.BibDedupe.Web.csproj
```

By default, development profiles run on:

- `https://localhost:7077`

Open the app in your browser and sign in with an authorized account.

## Running tests

```powershell
dotnet test src/Clc.BibDedupe.sln -c Release --filter 'TestCategory!=SqlIntegration'
```

See [testing instructions](tests/README.md) for disposable SQL Server, browser and MARC coverage.

## Configuration behavior notes

- **No DB connection string**: app uses in-memory/session services and test pair data.
- **No PAPI settings**: app uses local test XML records instead of Polaris API.
- **Authorized users list empty**: app uses SQL-backed authorization service.
- Omit `PairAssignmentCleanup.MinimumAssignmentAge` for six hours and `DecisionBatchNotifications.Enabled` for disabled notifications. Explicit JSON `null` and empty strings remain invalid for these two values.

## Deployment notes

For production deployments, make sure to:

- Provide secure secrets management for `settings.json` values (or override with environment variables).
- Use a persistent SQL Server for both app data and Hangfire storage.
- Configure HTTPS, reverse proxy settings, and host-level logging/monitoring.

### Upgrading an existing deployment to .NET 10

1. Build with the current .NET 10 SDK. Run `dotnet publish src/Clc.BibDedupe.Web -c Release -o <staging-directory>` into an empty directory. Keep secrets outside build artifacts.
2. Restrict staff access, drain active jobs, stop all workers and sites, and back up the previous publish directory, configuration, data protection keys and databases. Record active batches and pending jobs.
3. Install the current [.NET 10 Hosting Bundle](https://dotnet.microsoft.com/download/dotnet/10.0) on each IIS host after IIS is installed. Restart IIS services during the maintenance window. Verify the .NET 10 and ASP.NET Core 10 runtimes. Keep the previous runtime for rollback.
4. Replace the complete publish output at the existing application path. Preserve `Config/settings.json`, environment-specific settings, environment overrides, key access, local time zone and SQL permissions. Bring up one instance with staff access restricted, then the others after smoke checks.

This runtime upgrade needs no application SQL changes on an up-to-date installation. Hangfire.SqlServer 1.8.12 and 1.8.25 have identical installers targeting schema 9. Automatic preparation stays enabled, so check the actual schema and permissions before startup. Older stores can still receive eligible migrations. [Heavy migrations](https://docs.hangfire.io/en/latest/upgrade-guides/upgrading-to-hangfire-1.8.html) remain opt-in. Job methods, compatibility level 1.8 and serialization settings are unchanged.

SqlClient stays on the [6.1 LTS line](https://learn.microsoft.com/sql/connect/ado-net/sqlclient-driver-support-lifecycle) to preserve driver behavior. Keep the existing Polaris and Postmark clients until a live integration change is warranted. Both target .NET Standard 2.0. The explicit Microsoft.Bcl.Cryptography reference selects the [patched .NET 10 release](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) until IdentityModel raises its dependency floor.

**Smoke checks before reopening**

- Verify IIS startup, HTTPS, application path, CSS and links. Check real Entra sign-in, account selection, denied access, session expiry, pending warnings and sign-out.
- Check Pair List, Review, MARC and read-only Polaris holdings. Use designated test data for save, remove, Review again and deletion flags.
- Verify SQL access, Hangfire worker heartbeats, queues, recurring cleanup, batch history and notification configuration. Check an approved test batch only where safe.

**Rollback** requires stopping every new worker and restoring the prior complete app and settings together. Reconcile in-flight jobs first. Replacing binaries cannot undo storage migrations, committed decisions, Polaris changes or sent mail. Coordinate any database recovery with the DBA. The previous release includes a known identity vulnerability.

### Deletion-review flags (older installations)

If the flags table is missing, run `sqlcmd -b -S <server> -i sql/BibDedupe_Initialize.sql` with the existing deployment identity and confirm success. The repeatable script adds `clcdb.BibDedupe.DeletionReviewFlags` for new and existing installations. Existing application reader and writer permissions cover it. Follow the batch upgrade procedure below for legacy installations.

Review offers **Flag for deletion review** only with persistent storage and a successful Polaris lookup showing zero item rows. Saving checks holdings again. Each reviewer can flag a Bib ID once across all pairs. Decisions shows the saved title when available. The flag remains until its owner removes it, even if items appear, a pair disappears or a separate merge removes the bib. Removal affects only that request.

The Decisions badge, totals and submission cover ordinary decisions only. Flags never enter batch processing or change catalog records. Sample data cannot establish eligibility.

### Decision batch upgrade

1. Put the web application in maintenance mode on every instance to stop new submissions and queue edits. Record the application version and back up `clcdb` and Hangfire storage using your normal recovery procedure. Plan for any Polaris changes made after the backup.
2. Inspect Hangfire for `DecisionProcessingJob.ExecuteAsync(string userEmail)` in enqueued, scheduled, processing, and failed states. Let a job finish on the old version only when its reviewer, queue, and ownership are clear. Stop all old web instances and Hangfire workers and have a DBA confirm that their SQL processing requests and any transaction rollbacks have ended. Keep old workers stopped, including during a deployment restart.
3. Inspect active `BibDedupe.DecisionBatches` rows and related results, queue entries, and Hangfire jobs. Reconcile legacy active rows individually, including duplicates. Check the underlying bibliographic state for any interrupted work and remove only queue entries whose effects have been accounted for. Record the verified terminal outcome against its exact `BatchId` in the application's local time zone. Preserve the rows and existing results. A missing JobId or an old timestamp gives no assurance that the worker stopped.
4. Run `sqlcmd -b -S <server> -i sql/BibDedupe_Initialize.sql`. The script stops on an error and sets `ANSI_NULLS`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`, and `QUOTED_IDENTIFIER` ON, and `NUMERIC_ROUNDABORT` OFF. The batch schema, indexes, and queue version share a transaction. The script updates older active-reviewer indexes to include the terminal status columns. SQL Server assigns a `rowversion` to each existing queue entry and preserves its action. The new `ExecutionClaimAttemptId` column starts empty for existing batches. On upgrade the script rejects legacy active rows that predate the processing markers, rolls back that transaction, and leaves the rows for operator review. `-I` is optional.
5. Deploy the updated app to every instance before restarting workers. Point all workers for these batches at the same Hangfire SQL database and schema so they share the batch locks. The app needs its existing table access and permission to execute `BibDedupe.ProcessDecisionBatch` and `BibDedupe.CancelUnclaimedDecisionBatch`. Use a deployment identity with database and schema change permissions for initialization. The app's batch writes and SQL procedures set the required session options for the filtered index.
6. Start the updated instances with staff access still restricted. Check the database migration exit status, the active decision batch display, and Hangfire worker readiness. Confirm that the new job method accepts a batch ID. Verify that every app and worker host uses the application's local time zone and that SQL Server recognizes its Windows time-zone name in `sys.time_zone_info`. Restore normal access after readiness checks pass. Ask staff to reload Review and Decisions pages that were open during deployment. Re-review and removal require the rendered row version. Submission requires the displayed queue's full set of pair IDs and row versions. If another tab or request changes the queue, refresh and review the queue before confirming again.

The new worker logs and ignores legacy user-only jobs. Hangfire can display an ignored job as succeeded. Record that disposition when inspecting old jobs, and cancel pending legacy jobs through Hangfire when their outcome has been reconciled. Leave failed legacy jobs available for diagnosis. Review their original queue and effects before staff submit any remaining work as a new batch.

Before applying the migration, list legacy active rows along with their existing batch identities.

```sql
SELECT BatchId, UserEmail, JobId, StartedAt
FROM BibDedupe.DecisionBatches
WHERE CompletedAt IS NULL AND FailedAt IS NULL
ORDER BY UserEmail, StartedAt, BatchId;
```

Deploy and roll back the app, SQL procedures, and persisted jobs as a coordinated set. The old application calls the user-only SQL procedure signature, and new persisted jobs require the batch-specific worker method. Keep the maintenance window in place if deployment fails. Restoring the pre-upgrade application requires a compatible database and Hangfire state and reconciliation of any later bibliographic changes. An app-only rollback is unsafe.

### Decision batch recovery

Only one batch per reviewer can remain active. Reservation and queue edits share a reviewer-specific database lock. A reservation requires a nonempty queue, and the reviewer’s queue stays read-only until the batch is terminal. Hangfire invocations carry the originating `BatchId` and reviewer. A durable claim and a one-time SQL processing gate reject duplicate, terminal, and stale work before touching the queue. Result rows use the originating `BatchId`.

Each Hangfire delivery acquires `bib-dedupe:batch:<BatchId>` through its Hangfire storage connection before attempting the SQL claim. The worker holds the lock through processing, reconciliation, terminal SQL writes, and notification attempts, then releases it on exit. Same-batch deliveries occupy a worker slot while waiting in one-second acquisition intervals and check Hangfire cancellation between attempts. Other batches can run on available workers. A storage error propagates to Hangfire.

The lock depends on the Hangfire SQL session. SQL Server can release it when that session ends, even if the original worker continues catalog work through a separate connection. A storage outage or network partition can leave Hangfire and SQL showing different outcomes. The durable claim and the one-time SQL processing gate still protect against repeated catalog work. Reconcile uncertain outcomes using the SQL and catalog evidence.

Workers take one SQL session lock per bib ID in ascending order. Both locks cover eligibility and global history checks, the action, reindexing, and the history and result writes. Pairs with a shared bib wait for each other. Pairs with distinct bibs can run independently. A later reviewer receives an item failure if the pair already has successful history. The locks coordinate Bib Dedupe workers. External Polaris applications can still edit records independently.

Before work begins on an eligible pair, the worker saves its IDs in `ProcessingPairLowBibId` and `ProcessingPairHighBibId`. After saving the result it clears those fields and releases the locks. The dedicated processing connection ends the SQL session on interruption, releasing any session locks. An active recovery marker continues to protect both bibs. Another batch records an item failure for any pair sharing either bib and can continue its other decisions.

Review candidates and worker eligibility use the same Polaris Final status (`RecordStatusID = 1`) as `sql/populate_pairs.sql`. Missing records and retained Deleted records stay visible in the Decisions queue with their IDs and actions. Staff can remove those decisions, and they count in the submission confirmation. The worker records an item failure before catalog work if either record is unavailable.

Decisions and Batch History show **Awaiting final status** when SQL has recorded `ProcessingFinishedAt` and the batch is still active without a recovery diagnostic. Batch History shows the recorded results and counts. An active batch with a diagnostic shows **Awaiting recovery**. Open the batch details for the full diagnostic. Both active states block submissions for the reviewer. After successful reconciliation, Batch History shows **Completed** and keeps any saved diagnostic as a recovery note in the details. A terminal failure with `FailedAt` set shows **Failed**.

Each worker invocation generates a GUID that SQL saves in `ExecutionClaimAttemptId` with `ExecutionStartedAt`. The same update fills a blank `JobId` from Hangfire and requires any saved ID to match before granting the claim. If the write throws, the worker reads the reviewer's active batch. It continues only when the batch ID, claim GUID, and supplied job ID match and processing has yet to start. The SQL processing gate still controls entry to catalog work. A duplicate delivery gets its own GUID, even when Hangfire uses the same job ID.

When a claim is rejected, the worker reads the exact SQL batch and checks its saved Hangfire job ID. For the original job, a completed batch returns **Succeeded**, including after successful reconciliation with a saved recovery note. A terminal processing failure or a still-active claim returns **Failed** and points the operator to Batch History. Cancelled unclaimed reservations and unrelated or stale deliveries are harmless no-ops. An unreadable batch fails the delivery and logs both IDs. The rejected-claim path only reads SQL.

If processing throws, the worker reads the batch and its result counts together through a fresh SQL connection. Recovery requires the matching batch ID, reviewer, and claim GUID, a saved `ProcessingFinishedAt`, `ProcessingSucceeded = 1`, and an empty `FailedAt`. The worker logs the recovered acknowledgement and uses the saved total, success, and failure counts in the normal completion path. An overall SQL success can include failed individual decisions.

If the completion write throws or reports no changed row, the worker reads the exact `BatchId` through a fresh SQL connection. It confirms completion when the persisted claim GUID matches its invocation, `CompletedAt` is set, and `FailedAt` is empty. The worker logs the recovered acknowledgement and awaits the completion notification with the saved timestamp and processing summary. Hangfire can record the invocation as succeeded.

If the failure write throws or reports no changed row, the worker also reads the exact `BatchId` through a fresh SQL connection. A matching claim GUID, a saved `FailedAt`, and an empty `CompletedAt` confirm the failure. The worker logs the recovered acknowledgement, awaits the failure notification with the saved timestamp and diagnostic, and rethrows the original processing error.

If a claim write throws and the worker cannot confirm ownership, or if the worker cannot confirm a terminal status after processing, it tries to save a recovery diagnostic through its separate tracking connection and propagates the original error. The write requires the invocation's own claim GUID on the active batch and preserves any existing diagnostic. If the worker process stops before handling the error, or the database stays unavailable, an active reservation or claim can still have no diagnostic. Use the Hangfire and SQL evidence below to determine whether work is still running or needs reconciliation.

Decision batch timestamps and new result timestamps use the app and worker hosts' local time zone. SQL Server converts processing and cancellation times to that named zone using its daylight-saving rules, so the database host can use a different zone. Completion and failure writes use `DATETIME2` parameters to preserve fractional seconds. When SQL confirms the attempted local time, the notification carries the offset from that write attempt. If SQL saved a different local time, that value takes precedence. Historical `DATETIME2` values store local wall time only. During the repeated hour when daylight saving ends, two instants can have the same stored value. Use Hangfire timestamps and logs to identify which instant a historical entry represents.

| Batch evidence | Expected handling |
| --- | --- |
| Reservation commit throws after the insert returns a batch ID | The producer ends the original transaction and checks the exact batch and reviewer on a fresh SQL connection. It cancels only a matching active reservation that is still undispatched and unclaimed, preserves the queue and its versions, and records the reason in Batch History. The submission reports processing unavailable. If SQL remains unavailable or the producer cannot confirm recovery, use the logged batch ID and error to inspect that reservation before taking recovery action. |
| Preparing dispatch throws before calling Hangfire | The producer attempts to cancel the unclaimed reservation and saves the failure in Batch History even when the dispatch marker committed. After cancellation, staff can edit and resubmit the preserved queue. If cancellation cannot be confirmed, inspect the batch before taking recovery action. |
| `DispatchStartedAt` is empty | The producer has yet to acquire permission to enter Hangfire. If the producer was interrupted, cancel the unclaimed reservation using its `BatchId`. |
| `DispatchStartedAt` exists and `ExecutionStartedAt` is empty | Hangfire may have accepted the job even if creation threw or the JobId is blank. If Hangfire returns a definite cancellation, the producer conditionally cancels the unclaimed reservation. For exceptions or unknown outcomes, inspect Hangfire by batch ID and let a known pending job proceed, or explicitly cancel the unclaimed batch. |
| `JobId` is blank after dispatch | The producer retries attachment, then reads durable status. The worker saves the actual Hangfire ID when it claims the batch. Submission reports unavailable if attachment and reconciliation cannot confirm acceptance. The reservation stays in place, including during a reconciliation read failure. |
| `ExecutionStartedAt` exists, `ProcessingStartedAt` and `ProcessingFinishedAt` are empty | The worker claimed the batch. Check the claim GUID and Hangfire logs for an interrupted worker. Keep the reservation active until the worker's disposition and the SQL evidence are confirmed. |
| `ProcessingStartedAt` exists, `ProcessingFinishedAt` is empty | Work may still be running or may have stopped without writing an outcome. The claim stays active through worker restart. Duplicate delivery leaves it unchanged. |
| `CompletedAt` exists and `FailedAt` is empty | The batch is complete. If the worker reported an error, use the claim GUID and Hangfire logs to check whether it recovered the completion acknowledgement. Check the notification logs separately. |
| `FailedAt` exists and `CompletedAt` is empty | The batch is failed. Check the worker logs for the original processing error, any recovered failure acknowledgement, and any notification delivery error. |
| Active batch with `ProcessingFinishedAt` set and `ProcessingSucceeded = 1` | SQL finished processing, wrote the result rows, and consumed the queue. The worker can recover those results if it lost the processing acknowledgement. If the worker exits or cannot confirm the outcome, an operator can finalize the row from the saved evidence. |
| `ProcessingFinishedAt` exists, `ProcessingSucceeded = 0` | SQL stopped before attempting its first decision. The worker can safely persist failure and retain the queue. An operator may record that failure if the worker could not save it. |
| `ProcessingFinishedAt` exists, `ProcessingSucceeded` is empty | SQL stopped after decision work may have started. The batch stays active, with its queue and any earlier result rows preserved. Check `FailureMessage` for the pair, operation, and SQL error, then inspect SQL results and underlying bibliographic changes. |

An explicit reviewer validation error before catalog work is an ordinary item failure, so the batch can proceed to the next decision. An unexpected merge error requires reconciliation once catalog work may have started. This includes unindexing, reindexing after a commit, and failures to persist merge history or results. The worker stops at that decision and retains the claim. If reindexing also fails while recovering from a rollback, the diagnostic records both errors and the surviving bib ID. Verify the surviving record's index during reconciliation.

Polaris can remove a bibliographic record immediately or retain it in Deleted status until purging. The merge verifies the losing record before committing. It accepts `(recordDeleted, recordMarkedForDeletion)` of `(1, 0)` when the row is absent, or `(0, 1)` when the row has `RecordStatusID = 4` (Deleted). Every other flag combination or disagreement with the catalog stops the batch for reconciliation. The public guides describe the catalog states and status column. Confirm the procedure's outputs for the installed Polaris build and retention settings on an authorized nonproduction instance before deployment. [Polaris cataloging guide](https://documentation.iii.com/polaris/6.7/PolarisStaffHelp/Cataloging/PKmanaging/Cleaning_Up_the_Catalog.htm), [Polaris database columns](https://documentation.iii.com/polaris/SimplyReports/7.3/Content/SimplyReportsHelp/DataCol.htm)

Inspect the exact batch and its result rows before any recovery write. The SQL examples assume a privileged operator connected to the application database.

```sql
DECLARE @BatchId int = 123;
SELECT BatchId, UserEmail, JobId, StartedAt, DispatchStartedAt, ExecutionStartedAt, ExecutionClaimAttemptId,
       ProcessingStartedAt, ProcessingFinishedAt, ProcessingSucceeded,
       ProcessingPairLowBibId, ProcessingPairHighBibId,
       CompletedAt, FailedAt, FailureMessage
FROM BibDedupe.DecisionBatches
WHERE BatchId = @BatchId;

SELECT LeftBibId, RightBibId, ActionId, Succeeded, ErrorMessage, ProcessedAt
FROM BibDedupe.DecisionBatchResults
WHERE BatchId = @BatchId
ORDER BY ResultId;
```

To cancel an unclaimed reservation, pass the inspected batch ID, an incident reference, and the application's Windows time-zone name. Use the name from `sys.time_zone_info` that corresponds to the app hosts' local zone. The procedure reports one affected row if it wins the race against the worker claim. It reports zero if the worker already claimed the batch or the row is terminal. A delayed job cannot acquire a claim after cancellation wins, and the queue remains available for staff.

```sql
EXEC BibDedupe.CancelUnclaimedDecisionBatch
    @BatchId = 123,
    @FailureMessage = N'Operator cancelled an unclaimed reservation (incident 456).',
    @BatchTimeZone = N'Eastern Standard Time';
```

For a claimed batch that needs manual recovery, freeze submissions and queue edits, stop all workers that might execute it, and confirm that their relevant SQL requests and rollbacks have ended. Inspect the reserved pair, queue, results, Hangfire details, and actual bibliographic state, including the survivor's index. A missing result row can follow a committed bibliographic operation. Keep an uncertain batch active until the effects can be reconciled. Preserve its claim GUID, execution timestamps, and pair IDs. When reconciling partial work, ensure that any verified applied decision has a global `PairDecisions` history entry before ending the reservation. Record any missing history, removal of accounted-for queue entries, and terminal failure in one transaction before reopening staff access.

For a confirmed successful SQL outcome or pre-work failure, use the exact batch and reviewer. Copy the persisted `ProcessingFinishedAt` into the appropriate terminal field when the outcome was written by this version. If reconciling earlier timestamps, verify their source zone before copying them. When recording a new operator timestamp for reconciled partial work, use `CONVERT(DATETIME2, SYSDATETIMEOFFSET() AT TIME ZONE @BatchTimeZone)` with the application's zone. Run the matching update below and check that exactly one row changed before reopening access.

```sql
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;

-- Confirmed success
UPDATE BibDedupe.DecisionBatches
SET CompletedAt = ProcessingFinishedAt
WHERE BatchId = 123 AND UserEmail = N'reviewer@example.com'
  AND CompletedAt IS NULL AND FailedAt IS NULL
  AND ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 1;
SELECT @@ROWCOUNT AS ChangedRows;

-- Confirmed pre-work failure
UPDATE BibDedupe.DecisionBatches
SET FailedAt = ProcessingFinishedAt,
    FailureMessage = COALESCE(FailureMessage, N'Operator confirmed pre-work failure (incident 456).')
WHERE BatchId = 123 AND UserEmail = N'reviewer@example.com'
  AND CompletedAt IS NULL AND FailedAt IS NULL
  AND ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 0;
SELECT @@ROWCOUNT AS ChangedRows;
```

The worker sends notifications after it confirms terminal status and logs delivery failures without changing the outcome. A worker process that exits between saving a terminal status and attempting notification can leave a completed or failed batch without an email. Manual SQL recovery leaves any staff notification to the operator. Check the recorded outcome and delivery logs before contacting staff.
