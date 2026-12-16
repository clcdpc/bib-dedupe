using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Dapper;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.SqlServer;
using Hangfire.States;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class DecisionProcessingSqlIntegrationTests
{
    private const string Reviewer = "reviewer@example.test";
    private const string OtherReviewer = "other@example.test";
    private const string ProcessingReplyLock = "test-pause-processing-reply";
    private const string CrashWorkerConnectionVariable = "BIB_DEDUPE_TEST_CRASH_WORKER_CONNECTION";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task PendingCount_Excludes_Flags_And_Reservations_Until_Released()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, includeReviewPairs: true);
        var store = new SqlDecisionStore(db);
        var tracker = new SqlDecisionBatchTracker(db);
        await new SqlDeletionReviewFlagStore(db).SaveAsync(Reviewer, 10, "Left");
        Assert.AreEqual(0, await store.CountPendingAsync(Reviewer));
        Assert.IsTrue(await store.TryAddAsync(OtherReviewer, CreateDecision(10, 20, BibDupePairAction.Skip)));
        Assert.IsTrue(await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.NotDuplicate)));
        Assert.AreEqual(1, await store.CountPendingAsync(Reviewer));
        Assert.IsTrue(await store.TryAddAsync(Reviewer, CreateDecision(30, 40, BibDupePairAction.Skip)));
        Assert.AreEqual(2, await store.CountPendingAsync(Reviewer));

        var batch = await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        Assert.AreEqual(2, await store.CountAsync(Reviewer));
        Assert.AreEqual(0, await store.CountPendingAsync(Reviewer));
        Assert.AreEqual(1, await store.CountPendingAsync(OtherReviewer));
        Assert.IsTrue(await tracker.CancelUnclaimedAsync(batch!.BatchId, "Dispatch failed"));
        Assert.AreEqual(2, await store.CountPendingAsync(Reviewer));
    }

    [TestMethod]
    public async Task DeletionReview_concurrent_saves_and_versioned_removal_are_reviewer_scoped()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, includeReviewPairs: true);
        async Task Save(string email)
        {
            await using var connection = database.CreateConnection();
            await new SqlDeletionReviewFlagStore(connection).SaveAsync(email, 10, null);
        }

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Save(i % 2 == 0 ? Reviewer : OtherReviewer)));
        var flags = new SqlDeletionReviewFlagStore(db);
        var original = (await flags.GetAllAsync(Reviewer)).Single();
        Assert.AreEqual(10, original.BibId);
        Assert.IsNull(original.Title);
        Assert.AreNotEqual(default, original.CreatedAt);
        (await flags.GetFlaggedIdsAsync(Reviewer, 10, 20)).Should().Equal(10);
        (await flags.GetFlaggedIdsAsync(Reviewer, 30, 10)).Should().Equal(10);
        (await flags.GetFlaggedIdsAsync(Reviewer, 30, 40)).Should().BeEmpty();
        await flags.SaveAsync(Reviewer, 10, "other pair");
        Assert.IsFalse(await flags.RemoveAsync(OtherReviewer, 10, original.Version));
        Assert.IsTrue(await flags.RemoveAsync(Reviewer, 10, original.Version));
        (await flags.GetFlaggedIdsAsync(Reviewer, 10, 20)).Should().BeEmpty();
        (await flags.GetFlaggedIdsAsync(OtherReviewer, 10, 20)).Should().Equal(10);
        Assert.IsFalse(await flags.RemoveAsync(Reviewer, 10, original.Version));
        await flags.SaveAsync(Reviewer, 10, "replacement");
        await Task.WhenAll(Save(Reviewer), flags.RemoveAsync(Reviewer, 10, original.Version));
        Assert.AreEqual("replacement", (await flags.GetAllAsync(Reviewer)).Single().Title);
        Assert.AreEqual(10, (await flags.GetAllAsync(OtherReviewer)).Single().BibId);
        Assert.AreEqual(0, await new SqlDecisionStore(db).CountAsync(Reviewer));
        Assert.AreEqual(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects"));
    }

    [TestMethod]
    public async Task DeletionReview_flags_alone_never_dispatch_and_mixed_submission_only_executes_the_decision()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", includeReviewPairs: true);
        await db.ExecuteAsync("INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1)", new { Reviewer });
        var flags = new SqlDeletionReviewFlagStore(db);
        var repository = new BibDupePairRepository(db);
        var actions = await repository.GetValidActionsAsync(10, 20, Reviewer);
        await flags.SaveAsync(Reviewer, 20, "Right");
        (await repository.GetValidActionsAsync(10, 20, Reviewer)).Should().BeEquivalentTo(actions);
        Assert.IsNotNull(await repository.GetByBibIdsAsync(10, 20, OtherReviewer));
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        await using var submitDb = database.CreateConnection();
        await submitDb.OpenAsync();
        var tracker = new SqlDecisionBatchTracker(submitDb);
        var service = new DecisionSubmissionService(tracker, new SqlDecisionProcessingExecutor(submitDb),
            jobs.Object, NullLogger<DecisionSubmissionService>.Instance);
        var empty = await service.SubmitAsync(Reviewer, new HashSet<string>());
        Assert.AreEqual(DecisionSubmissionResult.NoDecisions().ErrorMessage, empty.ErrorMessage);
        jobs.VerifyNoOtherCalls();
        Assert.AreEqual(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatches"));
        Assert.AreEqual(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects"));

        var decisions = new SqlDecisionStore(db);
        Assert.IsTrue(await decisions.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.KeepLeft)));
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        Assert.AreEqual(1, snapshot.Count);
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns("job-1");
        Task<DecisionSubmissionResult> submission = null!;
        await WithQueueLockedAsync(database, db, async () =>
        {
            submission = service.SubmitAsync(Reviewer, snapshot);
            await flags.SaveAsync(Reviewer, 10, "Left");
            Assert.IsFalse(submission.IsCompleted);
        });
        var result = await submission;
        Assert.IsTrue(result.Success, result.ErrorMessage);
        jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(DecisionProcessingJob)), It.IsAny<EnqueuedState>()), Times.Once);
        var batchId = result.BatchStatus!.BatchId;
        Assert.IsTrue(await tracker.TryClaimAsync(batchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now));
        var summary = await new SqlDecisionProcessingExecutor(db).ExecuteAsync(batchId, Reviewer);
        Assert.AreEqual(1, summary.SucceededCount);
        Assert.AreEqual(1, summary.TotalDecisions);
        Assert.IsTrue(await tracker.CompleteAsync(batchId, DateTimeOffset.Now));
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal("UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib");
        Assert.AreEqual(0, await decisions.CountAsync(Reviewer));
        Assert.AreEqual(0, await decisions.CountPendingAsync(Reviewer));
        var history = (await new SqlDecisionBatchHistoryService(db).GetHistoryAsync(Reviewer)).Single();
        Assert.AreEqual(BibDupePairAction.KeepLeft, history.Results.Single().Action);
        await db.ExecuteAsync("DELETE FROM BibDedupe.Pairs");
        Assert.AreEqual(0, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 20"));
        await using var fresh = database.CreateConnection();
        var reopened = new SqlDeletionReviewFlagStore(fresh);
        var saved = (await reopened.GetAllAsync(Reviewer)).Single(f => f.BibId == 20);
        Assert.AreEqual("Right", saved.Title);
        Assert.IsTrue(await reopened.RemoveAsync(Reviewer, 20, saved.Version));
        Assert.AreEqual(10, (await reopened.GetAllAsync(Reviewer)).Single().BibId);
    }

    [TestMethod]
    public async Task Concurrent_Submissions_Reserve_Once_Per_Reviewer_And_Find_Active_Batches_Before_Newer_History()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        await db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, CompletedAt)
            VALUES (@Reviewer, 'newer-history', '2099-01-01T09:00:00', '2099-01-01T09:01:00');
            """, new { Reviewer });

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestsChecked = 0;
        var executor = new Mock<IDecisionProcessingExecutor>();
        executor.Setup(e => e.CanProcessAsync()).Returns(() =>
        {
            if (Interlocked.Increment(ref requestsChecked) == 3)
            {
                ready.SetResult(true);
            }

            return ready.Task;
        });
        var jobs = new Mock<IBackgroundJobClient>();
        var scheduled = 0;
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>()))
            .Returns(() => $"job-{Interlocked.Increment(ref scheduled)}");

        async Task<DecisionSubmissionResult> SubmitAsync(string reviewer)
        {
            await using var connection = database.CreateConnection();
            var service = new DecisionSubmissionService(new SqlDecisionBatchTracker(connection), executor.Object,
                jobs.Object, NullLogger<DecisionSubmissionService>.Instance);
            return await service.SubmitAsync(reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(connection, reviewer));
        }

        var attempts = await Task.WhenAll(SubmitAsync(Reviewer), SubmitAsync(Reviewer), SubmitAsync(OtherReviewer))
            .WaitAsync(TestTimeout);

        attempts.Take(2).Count(result => result.Success).Should().Be(1);
        var reviewerBatch = (await new SqlDecisionBatchTracker(db).GetCurrentAsync(Reviewer))!;
        attempts.Take(2).Select(result => result.BatchStatus?.BatchId).Should().Equal(reviewerBatch.BatchId, reviewerBatch.BatchId);
        attempts.Take(2).Single(result => !result.Success).ErrorMessage
            .Should().Be(DecisionSubmissionResult.AlreadyInProgress(reviewerBatch).ErrorMessage);
        attempts[2].Success.Should().BeTrue();
        attempts[2].BatchStatus!.BatchId.Should().NotBe(reviewerBatch.BatchId);
        (await SubmitAsync("empty@example.test")).ErrorMessage.Should().Be(DecisionSubmissionResult.NoDecisions().ErrorMessage);
        scheduled.Should().Be(2);
        (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatches")).Should().Be(3);
    }

    [DataTestMethod]
    [DataRow("lost acknowledgement")]
    [DataRow("rollback")]
    [DataRow("read failure")]
    [DataRow("cancellation failure")]
    [DataRow("dispatched")]
    [DataRow("claimed")]
    [DataRow("different reviewer")]
    [DataRow("later reservation")]
    public async Task Reservation_Commit_Failure_Reconciles_Only_The_Inserted_Batch(string fault)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        (await store.TryAddAsync(Reviewer, CreateDecision(30, 40, BibDupePairAction.Skip))).Should().BeTrue();
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        if (fault == "cancellation failure")
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.RejectCancellation ON BibDedupe.DecisionBatches AFTER UPDATE AS
                IF UPDATE(FailedAt)
                    THROW 51105, 'Synthetic failure cancelling the reservation.', 1;
                """);
        }

        await using var reserveDb = database.CreateConnection();
        await reserveDb.OpenAsync();
        var reservationConnectionId = reserveDb.ClientConnectionId;
        var trackerLogger = new TestLogger<SqlDecisionBatchTracker>();
        var submissionLogger = new TestLogger<DecisionSubmissionService>();
        var tracker = new SqlDecisionBatchTracker(reserveDb, trackerLogger);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var submission = new DecisionSubmissionService(tracker, new SqlDecisionProcessingExecutor(db), jobs.Object, submissionLogger);

        var commitError = new TimeoutException("Synthetic reservation commit failure.");
        var readError = new TimeoutException("Synthetic reconciliation read failure.");
        var failBeforeCommit = fault is "rollback" or "later reservation";
        var commitFailed = false;
        Guid? recoveryConnectionId = null;
        int? originalTransactionCount = null;
        int batchId = 0;
        DecisionBatchStatus? laterReservation = null;

        void InjectFault(KeyValuePair<string, object?> notification)
        {
            if (failBeforeCommit && notification.Value is SqlClientTransactionCommitBefore
                { Connection: var committing } && ReferenceEquals(committing, reserveDb))
            {
                commitFailed = true;
                throw commitError;
            }

            if (!failBeforeCommit && notification.Value is SqlClientTransactionCommitAfter
                { Operation: nameof(SqlTransaction.Commit), Connection: var committed } && ReferenceEquals(committed, reserveDb))
            {
                commitFailed = true;
                var committedBatchId = db.QuerySingle<int>("SELECT BatchId FROM BibDedupe.DecisionBatches;");
                if (fault is "dispatched" or "claimed")
                {
                    var dispatchTracker = new SqlDecisionBatchTracker(db);
                    dispatchTracker.TryBeginDispatchAsync(committedBatchId, DateTimeOffset.Now)
                        .GetAwaiter().GetResult().Should().BeTrue();
                    if (fault == "claimed")
                    {
                        dispatchTracker.TryClaimAsync(committedBatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)
                            .GetAwaiter().GetResult().Should().BeTrue();
                    }
                }
                else if (fault == "different reviewer")
                {
                    db.Execute("UPDATE BibDedupe.DecisionBatches SET UserEmail = @OtherReviewer WHERE BatchId = @committedBatchId;",
                        new { OtherReviewer, committedBatchId }).Should().Be(1);
                }

                throw commitError;
            }

            if (commitFailed && recoveryConnectionId is null &&
                notification.Value is SqlClientCommandBefore { Command.Connection: { } recoveryDb } &&
                recoveryDb.Database == database.DatabaseName &&
                !ReferenceEquals(recoveryDb, reserveDb) && !ReferenceEquals(recoveryDb, db))
            {
                recoveryConnectionId = recoveryDb.ClientConnectionId;
                originalTransactionCount = reserveDb.State == ConnectionState.Closed ? 0 :
                    reserveDb.QuerySingle<int>("SELECT @@TRANCOUNT;");
                batchId = db.QuerySingle<int>("SELECT CONVERT(int, IDENT_CURRENT(N'BibDedupe.DecisionBatches'));");

                if (fault == "later reservation")
                {
                    laterReservation = new SqlDecisionBatchTracker(db).StartAsync(Reviewer, DateTimeOffset.Now, snapshot)
                        .GetAwaiter().GetResult();
                }
                else if (fault == "read failure")
                {
                    throw readError;
                }
            }
        }

        var subscriptions = new ConcurrentBag<IDisposable>();
        var commands = new DiagnosticObserver<KeyValuePair<string, object?>>(InjectFault);
        var listeners = new DiagnosticObserver<DiagnosticListener>(listener =>
        {
            if (listener.Name == "SqlClientDiagnosticListener")
            {
                subscriptions.Add(listener.Subscribe(commands, name =>
                    name is SqlClientTransactionCommitBefore.Name or SqlClientTransactionCommitAfter.Name or SqlClientCommandBefore.Name));
            }
        });
        using (DiagnosticListener.AllListeners.Subscribe(listeners))
        {
            try
            {
                (await submission.SubmitAsync(Reviewer, snapshot)).Should().BeEquivalentTo(DecisionSubmissionResult.ProcessingUnavailable());
            }
            finally
            {
                foreach (var subscription in subscriptions)
                {
                    subscription.Dispose();
                }
            }
        }

        jobs.VerifyNoOtherCalls();
        commitFailed.Should().BeTrue();
        recoveryConnectionId.Should().NotBeNull().And.NotBe(reservationConnectionId);
        originalTransactionCount.Should().Be(0);
        batchId.Should().BePositive();
        trackerLogger.Entries.Should().Contain(entry => entry.Exception == commitError && entry.Message.Contains($"batch {batchId}"));
        submissionLogger.Entries.Should().Contain(entry => entry.Exception == commitError);
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).Should().BeEquivalentTo(snapshot);

        var observer = new SqlDecisionBatchTracker(db);
        var original = await observer.GetByBatchIdAsync(batchId);
        if (failBeforeCommit)
        {
            original.Should().BeNull();
            var active = await observer.GetCurrentAsync(Reviewer);
            if (fault == "later reservation")
            {
                laterReservation.Should().NotBeNull();
                laterReservation!.BatchId.Should().BeGreaterThan(batchId);
                active.Should().BeEquivalentTo(laterReservation);
            }
            else
            {
                active.Should().BeNull();
            }
            return;
        }

        original.Should().NotBeNull();
        if (fault != "lost acknowledgement")
        {
            original!.IsTerminal.Should().BeFalse();
            original.DispatchStartedAt.HasValue.Should().Be(fault is "dispatched" or "claimed");
            original.ExecutionStartedAt.HasValue.Should().Be(fault == "claimed");
            original.FailureMessage.Should().BeNull();
            var owner = fault == "different reviewer" ? OtherReviewer : Reviewer;
            (await observer.GetCurrentAsync(owner)).Should().BeEquivalentTo(original);
            if (fault is "read failure" or "cancellation failure")
            {
                trackerLogger.Entries.Should().Contain(entry => entry.Message.Contains($"reconcile the reservation for decision batch {batchId}")
                    && (entry.Exception == readError || entry.Exception is SqlException && ((SqlException)entry.Exception).Number == 51105));
            }
            return;
        }

        original!.IsFailed.Should().BeTrue();
        original.JobId.Should().BeEmpty();
        original.DispatchStartedAt.Should().BeNull();
        original.ExecutionStartedAt.Should().BeNull();
        original.ExecutionClaimAttemptId.Should().BeNull();
        var history = await new SqlDecisionBatchHistoryService(db).GetHistoryAsync(Reviewer);
        history.Should().ContainSingle(batch => batch.BatchId == batchId && batch.HasFailed);
        var historyPage = await DecisionViewRenderer.RenderAsync("Batches", new DecisionBatchHistoryViewModel { Batches = history });
        historyPage.QuerySelector(".batch-failure-alert")!.TextContent
            .Should().Contain("reservation commit could not be confirmed").And.Contain(commitError.Message);

        var version = await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue WHERE LeftBibId = 10;");
        (await store.UpdateAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.NotDuplicate), version)).Should().BeTrue();
        var removedVersion = await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue WHERE LeftBibId = 30;");
        (await store.RemoveAsync(Reviewer, 30, 40, removedVersion)).Should().BeTrue();

        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns("next-job");
        var retry = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        retry.Success.Should().BeTrue();
        retry.BatchStatus!.BatchId.Should().BeGreaterThan(batchId);
        retry.BatchStatus.JobId.Should().Be("next-job");
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>()), Times.Once);
        (await observer.GetByBatchIdAsync(batchId)).Should().BeEquivalentTo(original);
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Pre_Enqueue_Dispatch_Failures_Cancel_An_Unclaimed_Batch_And_Preserve_The_Queue(
        bool commitDispatch, bool failCancellation)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var flags = new SqlDeletionReviewFlagStore(db);
        await flags.SaveAsync(Reviewer, 10, null);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var tracker = new SqlDecisionBatchTracker(db);
        if (!commitDispatch || failCancellation)
        {
            var rejectedColumn = commitDispatch ? "FailedAt" : "DispatchStartedAt";
            await db.ExecuteAsync($"""
                CREATE TRIGGER BibDedupe.RejectBatchUpdate ON BibDedupe.DecisionBatches AFTER UPDATE AS
                BEGIN
                    IF UPDATE({rejectedColumn})
                        THROW 51105, 'Synthetic failure writing {rejectedColumn}.', 1;
                END;
                """);
        }

        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.GetCurrentAsync(Reviewer)).Returns(() => tracker.GetCurrentAsync(Reviewer));
        interrupted.Setup(t => t.StartAsync(Reviewer, It.IsAny<DateTimeOffset>(), snapshot))
            .Returns<string, DateTimeOffset, IReadOnlySet<string>>(tracker.StartAsync);
        const string lostAcknowledgement = "Dispatch marker acknowledgement lost.";
        interrupted.Setup(t => t.TryBeginDispatchAsync(It.IsAny<int>(), It.IsAny<DateTimeOffset>()))
            .Returns(async (int batchId, DateTimeOffset at) =>
            {
                (await tracker.TryBeginDispatchAsync(batchId, at)).Should().BeTrue();
                throw new InvalidOperationException(lostAcknowledgement);
            });
        interrupted.Setup(t => t.CancelUnclaimedAsync(It.IsAny<int>(), It.IsAny<string>()))
            .Returns<int, string>(tracker.CancelUnclaimedAsync);
        interrupted.Setup(t => t.GetByBatchIdAsync(It.IsAny<int>())).Returns<int>(tracker.GetByBatchIdAsync);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var executor = new SqlDecisionProcessingExecutor(db);
        var logger = new TestLogger<DecisionSubmissionService>();
        var service = new DecisionSubmissionService(interrupted.Object, executor, jobs.Object, logger);

        (await service.SubmitAsync(Reviewer, snapshot)).Should().BeEquivalentTo(DecisionSubmissionResult.ProcessingUnavailable());
        jobs.VerifyNoOtherCalls();
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).Should().BeEquivalentTo(snapshot);
        var id = await db.QuerySingleAsync<int>("SELECT BatchId FROM BibDedupe.DecisionBatches");
        var batch = (await tracker.GetByBatchIdAsync(id))!;
        batch.JobId.Should().BeEmpty();
        batch.ExecutionStartedAt.Should().BeNull();
        batch.DispatchStartedAt.HasValue.Should().Be(commitDispatch);

        var retry = new DecisionSubmissionService(tracker, executor, jobs.Object, logger);
        if (failCancellation)
        {
            batch.FailedAt.Should().BeNull();
            logger.Entries.Should().Contain(entry => entry.Message.Contains("Could not persist cancellation"));
            (await retry.SubmitAsync(Reviewer, snapshot)).Should().BeEquivalentTo(DecisionSubmissionResult.AlreadyInProgress(batch));
            jobs.VerifyNoOtherCalls();
        }
        else
        {
            batch.FailedAt.Should().NotBeNull();
            batch.FailureMessage.Should().Contain("before calling Hangfire")
                .And.Contain(commitDispatch ? lostAcknowledgement : "Synthetic failure writing DispatchStartedAt.");
            (await tracker.GetCurrentAsync(Reviewer)).Should().BeNull();

            await db.ExecuteAsync("DROP TRIGGER IF EXISTS BibDedupe.RejectBatchUpdate;");
            var version = await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue");
            (await store.UpdateAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.NotDuplicate), version))
                .Should().BeTrue();
            jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns("retry-job");
            var resubmitted = await retry.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
            resubmitted.Success.Should().BeTrue();
            resubmitted.BatchStatus!.BatchId.Should().NotBe(id);
            resubmitted.BatchStatus.JobId.Should().Be("retry-job");
        }

        Assert.AreEqual(10, (await flags.GetAllAsync(Reviewer)).Single().BibId);
        interrupted.Verify(t => t.CancelUnclaimedAsync(id, It.IsAny<string>()), Times.Once);
        interrupted.Verify(t => t.GetByBatchIdAsync(It.IsAny<int>()), Times.Never);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Hangfire_Accepts_An_Untracked_Job_And_Delayed_Delivery_Cannot_Touch_The_Next_Batch(bool loseAcknowledgement)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var storage = new SqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false
        });
        var client = new BackgroundJobClient(storage);
        var acknowledgingClient = new AcknowledgingClient(client, loseAcknowledgement);
        var submission = new DecisionSubmissionService(tracker, executor, acknowledgingClient,
            NullLogger<DecisionSubmissionService>.Instance);
        await AddDecisionsAsync(db);

        if (!loseAcknowledgement)
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.DenyJobIdAttachment ON BibDedupe.DecisionBatches AFTER UPDATE AS
                BEGIN
                    IF UPDATE(JobId)
                        THROW 51090, 'Synthetic JobId attachment failure.', 1;
                END;
                """);
        }

        (await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer))).Success.Should().BeFalse();
        var batchA = (await tracker.GetCurrentAsync(Reviewer))!;
        batchA.Should().NotBeNull();
        batchA.JobId.Should().BeEmpty();
        batchA.ExecutionStartedAt.Should().BeNull();
        var jobId = acknowledgingClient.AcceptedJobId!;
        using (var hangfireConnection = storage.GetConnection())
        {
            hangfireConnection.GetJobData(jobId).State.Should().Be(EnqueuedState.StateName);
        }

        await db.ExecuteAsync("""
            UPDATE BibDedupe.DecisionBatches SET StartedAt = DATEADD(minute, -15, StartedAt) WHERE BatchId = @BatchId;
            """, new { batchA.BatchId });
        var blocked = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        blocked.Success.Should().BeFalse();
        blocked.BatchStatus!.BatchId.Should().Be(batchA.BatchId);

        if (!loseAcknowledgement)
        {
            await db.ExecuteAsync("DROP TRIGGER BibDedupe.DenyJobIdAttachment;");
        }

        await using var workerConnection = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        if (loseAcknowledgement)
        {
            notifications.Setup(n => n.NotifyCompletedAsync(Reviewer,
                    It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 2 && s.SucceededCount == 1 && s.FailedCount == 1),
                    It.IsAny<DateTimeOffset>()))
                .Returns(Task.CompletedTask);
        }

        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(workerConnection),
            new SqlDecisionBatchTracker(workerConnection), notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        var observer = new PerformedJobs();
        if (!loseAcknowledgement)
        {
            (await tracker.CancelUnclaimedAsync(batchA.BatchId, "Operator verified that this reservation should be canceled."))
                .Should().BeTrue();
        }

        using var recoveryServer = loseAcknowledgement ? StartWorker(storage, worker, observer) : null;
        if (loseAcknowledgement)
        {
            (await observer.WaitAsync(jobId)).Should().BeNull();
            var completed = (await tracker.GetByBatchIdAsync(batchA.BatchId))!;
            completed.JobId.Should().Be(jobId);
            completed.CompletedAt.Should().NotBeNull();
            (await db.QueryAsync<(int BatchId, int LeftBibId, bool Succeeded)>(
                "SELECT BatchId, LeftBibId, Succeeded FROM BibDedupe.DecisionBatchResults ORDER BY LeftBibId"))
                .Should().Equal((batchA.BatchId, 10, true), (batchA.BatchId, 30, false));
        }

        await db.ExecuteAsync("""
            DELETE FROM BibDedupe.DecisionQueue WHERE UserEmail = @Reviewer;
            INSERT INTO BibDedupe.DecisionQueue(UserEmail, LeftBibId, RightBibId, ActionId) VALUES (@Reviewer, 90, 91, 3);
            """, new { Reviewer });
        var batchB = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        if (loseAcknowledgement)
        {
            jobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batchA.BatchId, Reviewer, null));
        }

        using var delayedServer = loseAcknowledgement ? null : StartWorker(storage, worker, observer);
        (await observer.WaitAsync(jobId)).Should().BeNull();
        var unaffected = (await tracker.GetCurrentAsync(Reviewer))!;
        unaffected.BatchId.Should().Be(batchB.BatchId);
        unaffected.ExecutionStartedAt.Should().BeNull();
        unaffected.IsTerminal.Should().BeFalse();
        (await tracker.CompleteAsync(batchA.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.TryClaimAsync(batchA.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.FailAsync(batchA.BatchId, DateTimeOffset.Now, "Late failure")).Should().BeFalse();
        (await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults WHERE BatchId = @BatchId", new { batchB.BatchId }))
            .Should().Be(0);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId"))
            .Should().Equal(50, 90);
        (await tracker.TryBeginDispatchAsync(batchB.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batchB.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();
        await executor.ExecuteAsync(batchB.BatchId, Reviewer);
        (await tracker.CompleteAsync(batchA.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        var oldBatch = await tracker.GetByBatchIdAsync(batchA.BatchId);
        (await tracker.TryRecordRecoveryDiagnosticAsync(batchA.BatchId,
            oldBatch?.ExecutionClaimAttemptId ?? Guid.NewGuid(), "Late recovery")).Should().BeFalse();
        (await tracker.GetByBatchIdAsync(batchA.BatchId)).Should().Be(oldBatch);
        var current = (await tracker.GetCurrentAsync(Reviewer))!;
        current.BatchId.Should().Be(batchB.BatchId);
        current.FailureMessage.Should().BeNull();
        (await tracker.CompleteAsync(batchB.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
            It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()), loseAcknowledgement ? Times.Once() : Times.Never());
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("recovery", DisplayName = "Hangfire retry preserves an active batch requiring recovery")]
    [DataRow("terminal", DisplayName = "Hangfire retry preserves a terminal processing failure")]
    [DataRow("attachment", DisplayName = "Hangfire retry stays Failed when separate JobId attachment is unavailable")]
    [DataRow("final status", DisplayName = "Hangfire retry stays Failed when final status and its diagnostic could not be saved")]
    public async Task Hangfire_Retry_Of_The_Original_Failed_Job_Does_Not_Reprocess(string failure)
    {
        var terminalFailure = failure == "terminal";
        var finalStatusFailure = failure == "final status";
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, finalStatusFailure ? "none" : "IndexBib");
        var flags = new SqlDeletionReviewFlagStore(db);
        await flags.SaveAsync(Reviewer, 20, null);
        await db.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 1);
            """, new { Reviewer });
        var queue = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, queue))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        var storage = new SqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false
        });
        var client = new BackgroundJobClient(storage);
        var jobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batch.BatchId, Reviewer, null));
        if (failure == "attachment")
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.RejectSeparateJobId ON BibDedupe.DecisionBatches AFTER UPDATE AS
                BEGIN
                    IF UPDATE(JobId) AND NOT UPDATE(ExecutionClaimAttemptId)
                        THROW 51104, 'Synthetic separate JobId attachment failure.', 1;
                END;
                """);
            await Assert.ThrowsExceptionAsync<SqlException>(() => tracker.SetJobIdAsync(batch.BatchId, jobId));
            (await tracker.GetByBatchIdAsync(batch.BatchId))!.JobId.Should().BeEmpty();
        }
        else
        {
            (await tracker.SetJobIdAsync(batch.BatchId, jobId)).JobId.Should().Be(jobId);
        }
        if (finalStatusFailure)
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.RejectFinalStatus ON BibDedupe.DecisionBatches AFTER UPDATE AS
                BEGIN
                    IF UPDATE(CompletedAt) OR UPDATE(FailureMessage)
                        THROW 51104, 'Synthetic final status and diagnostic write failure.', 1;
                END;
                """);
        }

        await using var processingDb = database.CreateConnection();
        await processingDb.OpenAsync();
        await using var trackingDb = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        if (terminalFailure)
        {
            notifications.Setup(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask);
        }
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(processingDb),
            new SqlDecisionBatchTracker(trackingDb), notifications.Object, logger);

        async Task<Exception?> RunJobAsync(string expectedState)
        {
            var observer = new PerformedJobs();
            using var server = StartWorker(storage, worker, observer);
            var error = await observer.WaitAsync(jobId);
            (await ReadFinalHangfireStateAsync(storage, jobId)).Should().Be(expectedState);
            return error?.GetBaseException();
        }

        Exception? originalError = null;
        if (terminalFailure)
        {
            await WithQueueLockedAsync(database, processingDb, async () => originalError = await RunJobAsync(FailedState.StateName));
        }
        else
        {
            originalError = await RunJobAsync(FailedState.StateName);
        }

        var errorNumber = terminalFailure ? 1222 : finalStatusFailure ? 51104 : 51100;
        originalError.Should().BeOfType<SqlException>().Which.Number.Should().Be(errorNumber);
        var original = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        original.ExecutionClaimAttemptId.Should().NotBeNull();
        original.IsFailed.Should().Be(terminalFailure);
        original.CompletedAt.Should().BeNull();
        if (finalStatusFailure)
        {
            original.ProcessingFinishedAt.Should().NotBeNull();
            original.FailureMessage.Should().BeNull();
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error &&
                e.Message.Contains("Failed to record a recovery diagnostic", StringComparison.Ordinal));
        }
        else
        {
            original.FailureMessage.Should().Contain(terminalFailure ? "Lock request time out period exceeded" : "Synthetic failure in IndexBib");
        }
        const string readMarkers = """
            SELECT ProcessingPairLowBibId, ProcessingPairHighBibId, ProcessingSucceeded
            FROM BibDedupe.DecisionBatches WHERE BatchId = @BatchId;
            """;
        var markers = await db.QuerySingleAsync<(int? Low, int? High, bool? Succeeded)>(readMarkers, new { batch.BatchId });
        markers.Should().Be(terminalFailure ? (null, null, false) : finalStatusFailure ? (null, null, true) : (10, 20, null));
        var savedQueue = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        savedQueue.SetEquals(finalStatusFailure ? [] : queue).Should().BeTrue();

        client.Requeue(jobId, FailedState.StateName).Should().BeTrue();
        var retryError = await RunJobAsync(FailedState.StateName);
        retryError.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain($"Decision batch {batch.BatchId}")
            .And.Contain(terminalFailure ? "processing failure" : "awaiting recovery");
        original.JobId.Should().Be(jobId);

        (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(original);
        if (finalStatusFailure)
        {
            await db.ExecuteAsync("DROP TRIGGER BibDedupe.RejectFinalStatus;");
            (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
            var reconciled = await tracker.GetByBatchIdAsync(batch.BatchId);
            client.Requeue(jobId, FailedState.StateName).Should().BeTrue();
            (await RunJobAsync(SucceededState.StateName)).Should().BeNull();
            (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(reconciled);
        }

        (await db.QuerySingleAsync<(int? Low, int? High, bool? Succeeded)>(readMarkers, new { batch.BatchId })).Should().Be(markers);
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).SetEquals(savedQueue).Should().BeTrue();
        Assert.AreEqual(20, (await flags.GetAllAsync(Reviewer)).Single().BibId);
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 20"))
            .Should().Be(terminalFailure ? 1 : 0);
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal(terminalFailure ? [] : ["UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib"]);
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults")).Should().Be(finalStatusFailure ? 1 : 0);
        notifications.Verify(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()),
            terminalFailure ? Times.Once() : Times.Never());
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("manual requeue", DisplayName = "Hangfire manual requeue waits while another batch completes")]
    [DataRow("expired lease", DisplayName = "Hangfire redelivery after a live job's lease expires waits for success")]
    [DataRow("processing failure", DisplayName = "Hangfire redelivery waits for the original worker's processing failure")]
    [DataRow("shutdown", DisplayName = "Hangfire shutdown requeues a delivery waiting for the batch lock")]
    public async Task Hangfire_Live_Redelivery_Waits_For_The_Original_Outcome(string delivery)
    {
        var failOriginal = delivery == "processing failure";
        var stopWaitingWorker = delivery == "shutdown";
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none");
        await db.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 1), (@OtherReviewer, 30, 40, 3);
            """, new { Reviewer, OtherReviewer });
        var options = new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false,
            SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
            QueuePollInterval = TimeSpan.Zero
        };
        var storage = new SqlServerStorage(database.ConnectionString, options);
        var otherStorage = new SqlServerStorage(database.ConnectionString, options);
        var client = new BackgroundJobClient(storage);
        var tracker = new SqlDecisionBatchTracker(db);
        var submission = new DecisionSubmissionService(tracker, new SqlDecisionProcessingExecutor(db), client,
            NullLogger<DecisionSubmissionService>.Instance);
        var queue = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var submitted = await submission.SubmitAsync(Reviewer, queue);
        submitted.Success.Should().BeTrue();
        var batch = submitted.BatchStatus!;
        var queueJob = new { JobId = long.Parse(batch.JobId, CultureInfo.InvariantCulture) };

        await using var processingDb = database.CreateConnection();
        await processingDb.OpenAsync();
        await using var trackingDb = database.CreateConnection();
        await using var duplicateDb = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var realExecutor = new SqlDecisionProcessingExecutor(processingDb);
        var gatedExecutor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        gatedExecutor.Setup(e => e.ExecuteAsync(batch.BatchId, Reviewer, default)).Returns(async () =>
        {
            if (failOriginal)
            {
                await PauseAsync();
            }
            var summary = await realExecutor.ExecuteAsync(batch.BatchId, Reviewer);
            if (!failOriginal)
            {
                await PauseAsync();
            }
            return summary;
        });
        async Task PauseAsync()
        {
            paused.SetResult();
            await resume.Task.WaitAsync(TestTimeout);
        }

        var originalObserver = new PerformedJobs();
        var duplicateObserver = new PerformedJobs();
        var original = new DecisionProcessingJob(gatedExecutor.Object, new SqlDecisionBatchTracker(trackingDb),
            notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        var duplicateExecutor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var duplicate = new DecisionProcessingJob(duplicateExecutor.Object, new SqlDecisionBatchTracker(duplicateDb),
            notifications.Object, NullLogger<DecisionProcessingJob>.Instance);

        var monitoring = storage.GetMonitoringApi();
        using var originalServer = StartWorker(storage, original, originalObserver);
        BackgroundJobServer? duplicateServer = null;
        DecisionBatchStatus active;
        try
        {
            await paused.Task.WaitAsync(TestTimeout);
            active = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
            active.ExecutionClaimAttemptId.Should().NotBeNull();
            active.IsTerminal.Should().BeFalse();
            active.ProcessingFinishedAt.HasValue.Should().Be(!failOriginal);
            if (delivery == "expired lease")
            {
                (await db.QuerySingleAsync<int>("""
                    UPDATE HangFire.JobQueue SET FetchedAt = DATEADD(minute, -10, GETUTCDATE()) WHERE JobId = @JobId;
                    SELECT @@ROWCOUNT;
                    """, queueJob)).Should().Be(1);
            }
            else
            {
                client.Requeue(batch.JobId, ProcessingState.StateName).Should().BeTrue();
            }

            duplicateServer = StartWorker(otherStorage, duplicate, duplicateObserver);
            var duplicateCompletion = duplicateObserver.WaitAsync(batch.JobId);
            var firstWait = await WaitForBatchLockAsync(db);
            await WaitForBatchLockAsync(db, firstWait);

            if (delivery == "manual requeue")
            {
                var other = await submission.SubmitAsync(OtherReviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, OtherReviewer));
                other.Success.Should().BeTrue();
                await using var otherDb = database.CreateConnection();
                var otherWorker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(otherDb),
                    new SqlDecisionBatchTracker(otherDb), Mock.Of<IDecisionBatchNotificationService>(),
                    NullLogger<DecisionProcessingJob>.Instance);
                using var otherServer = StartWorker(otherStorage, otherWorker, new PerformedJobs());
                (await ReadFinalHangfireStateAsync(storage, other.BatchStatus!.JobId)).Should().Be(SucceededState.StateName);
                (await tracker.GetByBatchIdAsync(other.BatchStatus.BatchId))!.IsCompleted.Should().BeTrue();
            }

            monitoring.JobDetails(batch.JobId).History.Select(s => s.StateName).Should().Equal(delivery == "expired lease"
                ? [ProcessingState.StateName, ProcessingState.StateName, EnqueuedState.StateName]
                : [ProcessingState.StateName, EnqueuedState.StateName, ProcessingState.StateName, EnqueuedState.StateName]);
            (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(active);
            duplicateCompletion.IsCompleted.Should().BeFalse();
            notifications.VerifyNoOtherCalls();

            if (stopWaitingWorker)
            {
                duplicateServer.SendStop();
                var shutdownError = (await duplicateCompletion)?.GetBaseException();
                shutdownError.Should().BeOfType<OperationCanceledException>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await duplicateServer.WaitForShutdownAsync(timeout.Token);
                (await db.QuerySingleAsync<int>("""
                    SELECT COUNT(*) FROM HangFire.JobQueue WHERE JobId = @JobId AND FetchedAt IS NULL;
                    """, queueJob)).Should().Be(1);
                monitoring.JobDetails(batch.JobId).History[0].StateName.Should().Be(ProcessingState.StateName);
                (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(active);
            }

            if (failOriginal)
            {
                await WithQueueLockedAsync(database, processingDb, async () =>
                {
                    resume.SetResult();
                    var error = await originalObserver.WaitAsync(batch.JobId);
                    error!.GetBaseException().Should().BeOfType<SqlException>().Which.Number.Should().Be(1222);
                });
            }
            else
            {
                resume.SetResult();
                (await originalObserver.WaitAsync(batch.JobId)).Should().BeNull();
            }

            if (!stopWaitingWorker)
            {
                var duplicateError = (await duplicateCompletion)?.GetBaseException();
                // The original worker can publish the terminal Hangfire state before the waiter checks cancellation.
                if (duplicateError is not JobAbortedException)
                {
                    if (failOriginal)
                    {
                        duplicateError.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("processing failure");
                    }
                    else
                    {
                        duplicateError.Should().BeNull();
                    }
                }
            }
        }
        finally
        {
            resume.TrySetResult();
            duplicateServer?.Dispose();
        }

        var expectedState = failOriginal ? FailedState.StateName : SucceededState.StateName;
        (await ReadFinalHangfireStateAsync(storage, batch.JobId)).Should().Be(expectedState);
        var outcome = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        outcome.JobId.Should().Be(batch.JobId);
        outcome.ExecutionClaimAttemptId.Should().Be(active.ExecutionClaimAttemptId);
        outcome.IsCompleted.Should().Be(!failOriginal);
        outcome.IsFailed.Should().Be(failOriginal);
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).SetEquals(failOriginal ? queue : []).Should().BeTrue();
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults WHERE BatchId = @BatchId",
            new { batch.BatchId })).Should().Be(failOriginal ? 0 : 1);
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal(failOriginal ? [] : ["UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib"]);
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
            It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 1 && s.SucceededCount == 1 && s.FailedCount == 0),
            It.IsAny<DateTimeOffset>()), failOriginal ? Times.Never() : Times.Once());
        notifications.Verify(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(),
            It.IsAny<string>()), failOriginal ? Times.Once() : Times.Never());
        notifications.VerifyNoOtherCalls();
        gatedExecutor.Verify(e => e.ExecuteAsync(batch.BatchId, Reviewer, default), Times.Once);
        duplicateExecutor.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Hangfire_Redelivery_After_Worker_Crash_Requires_Reconciliation()
    {
        // The same test runs the first worker in a separate process so it can be killed after SQL commits.
        var childConnection = Environment.GetEnvironmentVariable(CrashWorkerConnectionVariable);
        if (childConnection is not null)
        {
            await using var processingDb = new SqlConnection(childConnection);
            await using var trackingDb = new SqlConnection(childConnection);
            var childWorker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(processingDb),
                new SqlDecisionBatchTracker(trackingDb), Mock.Of<IDecisionBatchNotificationService>(),
                NullLogger<DecisionProcessingJob>.Instance);
            using var server = StartWorker(CreateCrashTestStorage(childConnection), childWorker, new PerformedJobs());
            await Task.Delay(TestTimeout * 2);
            Assert.Fail("The test did not stop the worker process.");
        }

        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", pauseProcessingReply: true);
        await db.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 1);
            """, new { Reviewer });
        var storage = CreateCrashTestStorage(database.ConnectionString);
        var client = new BackgroundJobClient(storage);
        var tracker = new SqlDecisionBatchTracker(db);
        var submission = new DecisionSubmissionService(tracker, new SqlDecisionProcessingExecutor(db), client,
            NullLogger<DecisionSubmissionService>.Instance);
        var started = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        started.Success.Should().BeTrue();
        var batch = started.BatchStatus!;

        await using (var blocker = database.CreateConnection())
        {
            await blocker.OpenAsync();
            (await blocker.QuerySingleAsync<int>("""
                DECLARE @Result int;
                EXEC @Result = sys.sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Session';
                SELECT @Result;
                """, new { Resource = ProcessingReplyLock })).Should().BeGreaterThanOrEqualTo(0);
            await StopWorkerAfterProcessingAsync(database.ConnectionString, tracker, batch.BatchId);
        }

        var monitoring = storage.GetMonitoringApi();
        monitoring.JobDetails(batch.JobId).History.Select(state => state.StateName)
            .Should().Equal(ProcessingState.StateName, EnqueuedState.StateName);
        var interrupted = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        interrupted.JobId.Should().Be(batch.JobId);
        interrupted.IsTerminal.Should().BeFalse();
        interrupted.FailureMessage.Should().BeNull();
        interrupted.ExecutionClaimAttemptId.Should().NotBeNull();
        var claimId = interrupted.ExecutionClaimAttemptId!.Value;
        const string resultQuery = """
            SELECT ResultId, LeftBibId, RightBibId, ActionId, Succeeded, ProcessedAt
            FROM BibDedupe.DecisionBatchResults WHERE BatchId = @BatchId ORDER BY ResultId;
            """;
        var results = await db.QueryAsync<(int Id, int Left, int Right, int Action, bool Succeeded, DateTime ProcessedAt)>(
            resultQuery, new { batch.BatchId });
        var result = results.Should().ContainSingle().Which;
        (result.Left, result.Right, result.Action, result.Succeeded).Should().Be((10, 20, 1, true));
        var processing = await tracker.GetSuccessfulProcessingAsync(batch.BatchId, Reviewer, claimId);
        processing.Should().BeEquivalentTo(new DecisionProcessingSummary { TotalDecisions = 1, SucceededCount = 1, FailedCount = 0 });
        var queue = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        queue.Should().BeEmpty();

        await using var retryDb = database.CreateConnection();
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor.Object, new SqlDecisionBatchTracker(retryDb), notifications.Object,
            NullLogger<DecisionProcessingJob>.Instance);

        async Task<Exception?> RunJobAsync(string expectedState)
        {
            var observer = new PerformedJobs();
            using var server = StartWorker(storage, worker, observer);
            var error = await observer.WaitAsync(batch.JobId);
            (await ReadFinalHangfireStateAsync(storage, batch.JobId)).Should().Be(expectedState);
            return error?.GetBaseException();
        }

        var retryError = await RunJobAsync(FailedState.StateName);
        retryError.Should().BeOfType<InvalidOperationException>().Which.Message
            .Should().Contain($"Decision batch {batch.BatchId}").And.Contain("awaiting recovery");
        monitoring.JobDetails(batch.JobId).History.Select(state => state.StateName)
            .Should().Equal(FailedState.StateName, ProcessingState.StateName, ProcessingState.StateName, EnqueuedState.StateName);
        (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(interrupted);
        (await submission.SubmitAsync(Reviewer, queue)).Should().BeEquivalentTo(DecisionSubmissionResult.AlreadyInProgress(interrupted));

        const string recoveryNote = "Operator verified the committed catalog outcome.";
        (await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimId, recoveryNote)).Should().BeTrue();
        (await tracker.CompleteAsync(batch.BatchId, interrupted.ProcessingFinishedAt!.Value)).Should().BeTrue();
        var reconciled = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        reconciled.CompletedAt.Should().Be(interrupted.ProcessingFinishedAt);
        reconciled.FailureMessage.Should().Be(recoveryNote);
        (await tracker.GetCurrentAsync(Reviewer)).Should().BeNull();
        client.Requeue(batch.JobId, FailedState.StateName).Should().BeTrue();
        (await RunJobAsync(SucceededState.StateName)).Should().BeNull();
        (await tracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(reconciled);

        (await tracker.GetSuccessfulProcessingAsync(batch.BatchId, Reviewer, claimId)).Should().BeEquivalentTo(processing);
        (await db.QueryAsync<(int Id, int Left, int Right, int Action, bool Succeeded, DateTime ProcessedAt)>(
            resultQuery, new { batch.BatchId })).Should().Equal(results);
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).Should().BeEmpty();
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal("UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib");
        executor.VerifyNoOtherCalls();
        notifications.VerifyNoOtherCalls();
    }


    [DataTestMethod]
    [DataRow(true, "2026-11-01T01:30:00.0012345-04:00", false, DisplayName = "Lost completion acknowledgement preserves the first fall-back instant")]
    [DataRow(false, "2026-11-01T01:30:00.0012345-05:00", false, DisplayName = "Unsuccessful completion result preserves the second fall-back instant")]
    [DataRow(false, "2026-11-01T01:30:00.0012345-04:00", true, DisplayName = "A different saved completion time takes precedence")]
    public async Task Hangfire_Reconciles_Durable_Completion_Without_Reprocessing(
        bool loseAcknowledgement, string completionTime, bool differentWallTime)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.Parse(completionTime, CultureInfo.InvariantCulture));
        var attemptedAt = clock.GetLocalNow();
        var savedAt = differentWallTime ? attemptedAt.AddSeconds(1) : attemptedAt;
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none");
        await db.ExecuteAsync("INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);", new { Reviewer });
        await AddDecisionsAsync(db);
        var observerTracker = new SqlDecisionBatchTracker(db);
        var batch = (await observerTracker.StartAsync(Reviewer, DateTimeOffset.Now,
            await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await observerTracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        await using var trackingDb = new SqlConnection(new SqlConnectionStringBuilder(database.ConnectionString)
        {
            ConnectRetryCount = 0
        }.ConnectionString);
        await trackingDb.OpenAsync();
        var trackingSession = await trackingDb.QuerySingleAsync<int>("SELECT @@SPID");
        var tracker = new SqlDecisionBatchTracker(trackingDb);
        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.TryClaimAsync(batch.BatchId, Reviewer, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<string?>()))
            .Returns<int, string, Guid, DateTimeOffset, string?>(tracker.TryClaimAsync);
        interrupted.Setup(t => t.GetByBatchIdAsync(batch.BatchId)).Returns<int>(tracker.GetByBatchIdAsync);
        var acknowledgementError = new InvalidOperationException("The completion acknowledgement was lost.");
        interrupted.Setup(t => t.CompleteAsync(batch.BatchId, It.IsAny<DateTimeOffset>()))
            .Returns(async (int id, DateTimeOffset timestamp) =>
            {
                timestamp.EqualsExact(attemptedAt).Should().BeTrue();
                (await tracker.CompleteAsync(id, savedAt)).Should().BeTrue();
                if (loseAcknowledgement)
                {
                    await db.ExecuteAsync($"KILL {trackingSession}");
                    throw acknowledgementError;
                }

                return false;
            });

        await using var processingDb = database.CreateConnection();
        var sqlExecutor = new SqlDecisionProcessingExecutor(processingDb);
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        DecisionProcessingSummary? originalSummary = null;
        executor.Setup(e => e.ExecuteAsync(batch.BatchId, Reviewer, default))
            .Returns(async () => originalSummary = await sqlExecutor.ExecuteAsync(batch.BatchId, Reviewer));
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        notifications.Setup(n => n.NotifyCompletedAsync(Reviewer, It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()))
            .Returns(Task.CompletedTask);
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(executor.Object, interrupted.Object, notifications.Object, logger, clock);
        var storage = new SqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false
        });
        var client = new BackgroundJobClient(storage);
        var observer = new PerformedJobs();
        var jobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batch.BatchId, Reviewer, null));
        using var server = StartWorker(storage, worker, observer);

        var workerError = await observer.WaitAsync(jobId);
        var completed = (await observerTracker.GetByBatchIdAsync(batch.BatchId))!;
        completed.JobId.Should().Be(jobId);
        completed.CompletedAt!.Value.DateTime.Should().Be(savedAt.DateTime);
        completed.FailedAt.Should().BeNull();
        var history = (await new SqlDecisionBatchHistoryService(db).GetHistoryAsync(Reviewer)).Single();
        (await ReadFinalHangfireStateAsync(storage, jobId)).Should().Be(SucceededState.StateName,
            $"Batch History has CompletedAt {history.CompletedAt:o}, the worker returned {workerError?.Message ?? "without error"}, " +
            $"and {notifications.Invocations.Count} notifications were attempted");
        workerError.Should().BeNull();

        // A duplicate delivery gets a usable tracking connection, as it would in a new worker scope.
        await trackingDb.CloseAsync();
        var duplicateJobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batch.BatchId, Reviewer, null));
        (await observer.WaitAsync(duplicateJobId)).Should().BeNull();
        (await ReadFinalHangfireStateAsync(storage, duplicateJobId)).Should().Be(SucceededState.StateName);

        executor.Verify(e => e.ExecuteAsync(batch.BatchId, Reviewer, default), Times.Once);
        (originalSummary!.TotalDecisions, originalSummary.SucceededCount, originalSummary.FailedCount).Should().Be((2, 1, 1));
        var expectedNotificationAt = differentWallTime ? completed.CompletedAt.Value : attemptedAt;
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
            It.Is<DecisionProcessingSummary>(s => ReferenceEquals(s, originalSummary)),
            It.Is<DateTimeOffset>(t => t.EqualsExact(expectedNotificationAt))), Times.Once);
        notifications.VerifyNoOtherCalls();
        interrupted.Verify(t => t.CompleteAsync(batch.BatchId, It.IsAny<DateTimeOffset>()), Times.Once);
        interrupted.Verify(t => t.GetByBatchIdAsync(batch.BatchId), Times.Exactly(2));
        interrupted.Verify(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        (await observerTracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(completed);
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal("UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib");
        (await db.QueryAsync<bool>("SELECT Succeeded FROM BibDedupe.DecisionBatchResults ORDER BY ResultId"))
            .Should().Equal(true, false);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning &&
            e.Message.Contains("Recovered completion", StringComparison.Ordinal) &&
            (loseAcknowledgement ? ReferenceEquals(e.Exception, acknowledgementError) : e.Exception is InvalidOperationException));
    }

    [TestMethod]
    public async Task Hangfire_Recovers_Processing_Results_When_The_Sql_Session_Ends_After_Commit()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", pauseProcessingReply: true);
        var flags = new SqlDeletionReviewFlagStore(db);
        await flags.SaveAsync(Reviewer, 20, null);
        await flags.SaveAsync(Reviewer, 30, null);
        await db.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, CompletedAt)
            VALUES (@Reviewer, 'earlier-job', SYSDATETIME(), SYSDATETIME());
            INSERT INTO BibDedupe.DecisionBatchResults (BatchId, LeftBibId, RightBibId, ActionId, Succeeded)
            VALUES (SCOPE_IDENTITY(), 70, 80, 2, 1);
            """, new { Reviewer });
        await AddDecisionsAsync(db);
        var observerTracker = new SqlDecisionBatchTracker(db);
        var batch = (await observerTracker.StartAsync(Reviewer, DateTimeOffset.Now,
            await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await observerTracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        await using var processingDb = database.CreateConnection();
        await processingDb.OpenAsync();
        var processingSession = await processingDb.QuerySingleAsync<int>("SELECT @@SPID");
        var blockerSession = await db.QuerySingleAsync<int>("SELECT @@SPID");
        (await db.QuerySingleAsync<int>("""
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Session';
            SELECT @Result;
            """, new { Resource = ProcessingReplyLock })).Should().BeGreaterThanOrEqualTo(0);
        await using var trackingDb = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        notifications.Setup(n => n.NotifyCompletedAsync(Reviewer, It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()))
            .Returns(Task.CompletedTask);
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(processingDb),
            new SqlDecisionBatchTracker(trackingDb), notifications.Object, logger);
        var storage = new SqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false
        });
        var client = new BackgroundJobClient(storage);
        var observer = new PerformedJobs();
        var jobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batch.BatchId, Reviewer, null));
        using var server = StartWorker(storage, worker, observer);
        var store = new SqlDecisionStore(db);

        try
        {
            await SqlTestDatabase.WaitForBlockAsync(db, processingSession, blockerSession, waitTimeout: TestTimeout);
            (await db.QuerySingleAsync<bool>(
                "SELECT ProcessingSucceeded FROM BibDedupe.DecisionBatches WHERE BatchId = @BatchId", new { batch.BatchId }))
                .Should().BeTrue();
            (await db.QueryAsync<bool>(
                "SELECT Succeeded FROM BibDedupe.DecisionBatchResults WHERE BatchId = @BatchId ORDER BY ResultId", new { batch.BatchId }))
                .Should().Equal(true, false);
            (await store.CountAsync(Reviewer)).Should().Be(0);
            var remove = (await flags.GetAllAsync(Reviewer)).Single(f => f.BibId == 30);
            Assert.IsTrue(await flags.RemoveAsync(Reviewer, 30, remove.Version));
            await db.ExecuteAsync($"KILL {processingSession}");
        }
        finally
        {
            await db.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource = @Resource, @LockOwner = 'Session';",
                new { Resource = ProcessingReplyLock });
        }

        var workerError = await observer.WaitAsync(jobId);
        (await ReadFinalHangfireStateAsync(storage, jobId)).Should().Be(SucceededState.StateName,
            $"SQL committed the mixed results and the worker returned {workerError?.Message ?? "without error"}");
        workerError.Should().BeNull();
        var completed = (await observerTracker.GetByBatchIdAsync(batch.BatchId))!;
        completed.CompletedAt.Should().NotBeNull();
        completed.FailedAt.Should().BeNull();
        completed.FailureMessage.Should().BeNull();
        (await observerTracker.GetCurrentAsync(Reviewer)).Should().BeNull();

        (await store.TryAddAsync(Reviewer, CreateDecision(60, 70, BibDupePairAction.Skip))).Should().BeTrue();
        var duplicateJobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batch.BatchId, Reviewer, null));
        (await observer.WaitAsync(duplicateJobId)).Should().BeNull();
        (await ReadFinalHangfireStateAsync(storage, duplicateJobId)).Should().Be(SucceededState.StateName);
        (await store.CountAsync(Reviewer)).Should().Be(1);
        (await observerTracker.GetByBatchIdAsync(batch.BatchId)).Should().Be(completed);
        Assert.AreEqual(20, (await flags.GetAllAsync(Reviewer)).Single().BibId);
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal("UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib");
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
            It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 2 && s.SucceededCount == 1 && s.FailedCount == 1),
            It.IsAny<DateTimeOffset>()), Times.Once);
        notifications.VerifyNoOtherCalls();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning &&
            e.Message.Contains("Recovered processing outcome", StringComparison.Ordinal));
    }

    [DataTestMethod]
    [DataRow("unknown outcome")]
    [DataRow("pre-work failure")]
    [DataRow("unfinished")]
    [DataRow("different claim")]
    [DataRow("different reviewer")]
    [DataRow("terminal failure")]
    [DataRow("read failure")]
    public async Task An_Unconfirmed_Processing_Outcome_Propagates_The_Original_Error(string fault)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now,
            await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        const string diagnostic = "Saved SQL diagnostic.";
        var processingError = new InvalidOperationException("Processing reply was interrupted.");
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        executor.Setup(e => e.ExecuteAsync(batch.BatchId, Reviewer, default)).Returns(async () =>
        {
            await db.ExecuteAsync("""
                UPDATE BibDedupe.DecisionBatches
                SET UserEmail = @Owner, ExecutionClaimAttemptId = COALESCE(@OtherClaim, ExecutionClaimAttemptId),
                    ProcessingFinishedAt = @FinishedAt, ProcessingSucceeded = @Succeeded,
                    FailedAt = @FailedAt, FailureMessage = @Diagnostic
                WHERE BatchId = @BatchId;
                INSERT INTO BibDedupe.DecisionBatchResults (BatchId, LeftBibId, RightBibId, ActionId, Succeeded)
                SELECT @BatchId, 10, 20, 3, 1 WHERE @HasResult = 1;
                """, new
            {
                batch.BatchId,
                Owner = fault == "different reviewer" ? OtherReviewer : Reviewer,
                OtherClaim = fault == "different claim" ? Guid.NewGuid() : (Guid?)null,
                FinishedAt = fault == "unfinished" ? (DateTime?)null : batch.StartedAt.LocalDateTime,
                Succeeded = fault == "unknown outcome" ? (bool?)null : fault != "pre-work failure",
                FailedAt = fault == "terminal failure" ? batch.StartedAt.LocalDateTime : (DateTime?)null,
                Diagnostic = diagnostic,
                HasResult = fault != "pre-work failure"
            });
            if (fault == "read failure")
            {
                await db.ExecuteAsync("DROP TABLE BibDedupe.DecisionBatchResults;");
            }

            throw processingError;
        });
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var hasFailure = fault is "pre-work failure" or "terminal failure";
        if (hasFailure)
        {
            notifications.Setup(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
                .Returns(Task.CompletedTask);
        }

        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(executor.Object, tracker, notifications.Object, logger);
        (await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer)))
            .Should().BeSameAs(processingError);
        var outcome = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        outcome.CompletedAt.Should().BeNull();
        outcome.FailedAt.HasValue.Should().Be(hasFailure);
        (await store.CountAsync(Reviewer)).Should().Be(1);
        if (fault != "pre-work failure")
        {
            outcome.FailureMessage.Should().Be(diagnostic);
        }
        if (fault == "read failure")
        {
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception is SqlException &&
                e.Message.Contains("Failed to read the processing outcome", StringComparison.Ordinal));
        }

        notifications.Verify(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()),
            hasFailure ? Times.Once() : Times.Never());
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Lost_Claim_Acknowledgement_Processes_Only_Once_And_Duplicate_Delivery_Cannot_Adopt_It()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        (await new SqlDecisionStore(db).TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        const string jobId = "same-job";
        var job = Job.FromExpression<DecisionProcessingJob>(worker => worker.ExecuteAsync(batch.BatchId, Reviewer, null));
        // Use no-op storage locks to exercise the durable claim protection on its own.
        var batchLock = Mock.Of<IDisposable>();
        var connection = Mock.Of<Hangfire.Storage.IStorageConnection>(c =>
            c.AcquireDistributedLock(It.IsAny<string>(), It.IsAny<TimeSpan>()) == batchLock);
        var context = new PerformContext(Mock.Of<JobStorage>(), connection,
            new BackgroundJob(jobId, job, DateTime.UtcNow), Mock.Of<IJobCancellationToken>());

        var claimCommitted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var duplicateError = new InvalidOperationException("Duplicate claim acknowledgement lost.");
        Guid duplicateClaimAttemptId = default;
        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.TryClaimAsync(batch.BatchId, Reviewer, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), jobId))
            .Returns(async (int id, string reviewer, Guid claimAttemptId, DateTimeOffset at, string? deliveredJobId) =>
            {
                if (!await tracker.TryClaimAsync(id, reviewer, claimAttemptId, at, deliveredJobId))
                {
                    duplicateClaimAttemptId = claimAttemptId;
                    throw duplicateError;
                }

                claimCommitted.SetResult(claimAttemptId);
                await releaseClaim.Task.WaitAsync(TestTimeout);
                throw new InvalidOperationException("Original claim acknowledgement lost after SQL committed.");
            });
        interrupted.Setup(t => t.GetCurrentAsync(Reviewer)).Returns(() => tracker.GetCurrentAsync(Reviewer));
        interrupted.Setup(t => t.CompleteAsync(batch.BatchId, It.IsAny<DateTimeOffset>()))
            .Returns<int, DateTimeOffset>(tracker.CompleteAsync);
        interrupted.Setup(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()))
            .Returns<int, Guid, string>(tracker.TryRecordRecoveryDiagnosticAsync);
        var notifications = new Mock<IDecisionBatchNotificationService>();
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(db), interrupted.Object,
            notifications.Object, NullLogger<DecisionProcessingJob>.Instance);

        var original = worker.ExecuteAsync(batch.BatchId, Reviewer, context);
        Guid originalClaimAttemptId;
        try
        {
            originalClaimAttemptId = await claimCommitted.Task.WaitAsync(TestTimeout);
            originalClaimAttemptId.Should().NotBeEmpty();
            var claimed = (await tracker.GetCurrentAsync(Reviewer))!;
            claimed.JobId.Should().Be(jobId);
            claimed.ExecutionClaimAttemptId.Should().Be(originalClaimAttemptId);
            claimed.ExecutionStartedAt.Should().NotBeNull();
            claimed.ProcessingStartedAt.Should().BeNull();
            await using var producer = database.CreateConnection();
            (await new SqlDecisionBatchTracker(producer).SetJobIdAsync(batch.BatchId, jobId)).Should().Be(claimed);

            (await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer, context)))
                .Should().BeSameAs(duplicateError);
            duplicateClaimAttemptId.Should().NotBeEmpty().And.NotBe(originalClaimAttemptId);
            (await tracker.GetCurrentAsync(Reviewer)).Should().Be(claimed);
        }
        finally
        {
            releaseClaim.SetResult();
            await original.WaitAsync(TestTimeout);
        }

        var completed = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        completed.ExecutionClaimAttemptId.Should().Be(originalClaimAttemptId);
        completed.ProcessingStartedAt.Should().NotBeNull();
        completed.CompletedAt.Should().NotBeNull();
        completed.FailureMessage.Should().BeNull();
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults")).Should().Be(1);
        (await new SqlDecisionStore(db).CountAsync(Reviewer)).Should().Be(0);
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer, It.IsAny<DecisionProcessingSummary>(),
            It.IsAny<DateTimeOffset>()), Times.Once);
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("before commit")]
    [DataRow("reconciliation read")]
    [DataRow("diagnostic write")]
    [DataRow("processing already started")]
    public async Task An_Unconfirmed_Or_Started_Claim_Does_Not_Enter_Processing(string fault)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        (await new SqlDecisionStore(db).TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, snapshot))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        var original = new InvalidOperationException("Synthetic claim error.");
        Guid? persistedClaim = null;
        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.TryClaimAsync(batch.BatchId, Reviewer, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null))
            .Returns(async (int id, string reviewer, Guid claimAttemptId, DateTimeOffset at, string? deliveredJobId) =>
            {
                if (fault != "before commit")
                {
                    (await tracker.TryClaimAsync(id, reviewer, claimAttemptId, at, deliveredJobId)).Should().BeTrue();
                    persistedClaim = claimAttemptId;
                }

                if (fault == "processing already started")
                {
                    await db.ExecuteAsync("""
                        UPDATE BibDedupe.DecisionBatches SET ProcessingStartedAt = ExecutionStartedAt WHERE BatchId = @id;
                        """, new { id });
                }

                throw original;
            });
        var read = interrupted.Setup(t => t.GetCurrentAsync(Reviewer));
        if (fault is "reconciliation read" or "diagnostic write")
        {
            read.ThrowsAsync(new IOException("Synthetic reconciliation read failure."));
        }
        else
        {
            read.Returns(() => tracker.GetCurrentAsync(Reviewer));
        }

        var diagnostic = interrupted.Setup(t =>
            t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()));
        if (fault == "diagnostic write")
        {
            diagnostic.ThrowsAsync(new IOException("Synthetic diagnostic write failure."));
        }
        else
        {
            diagnostic.Returns<int, Guid, string>(tracker.TryRecordRecoveryDiagnosticAsync);
        }

        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor.Object, interrupted.Object, notifications.Object, NullLogger<DecisionProcessingJob>.Instance);

        (await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer)))
            .Should().BeSameAs(original);
        executor.VerifyNoOtherCalls();
        notifications.VerifyNoOtherCalls();
        var active = (await tracker.GetCurrentAsync(Reviewer))!;
        active.ExecutionClaimAttemptId.Should().Be(persistedClaim);
        active.ExecutionStartedAt.HasValue.Should().Be(persistedClaim.HasValue);
        active.ProcessingStartedAt.HasValue.Should().Be(fault == "processing already started");
        if (fault is "reconciliation read" or "processing already started")
        {
            active.FailureMessage.Should().Contain("execution claim could not be confirmed").And.Contain(original.Message);
        }
        else
        {
            active.FailureMessage.Should().BeNull();
        }

        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).Should().BeEquivalentTo(snapshot);
    }

    [TestMethod]
    public async Task Concurrent_Sql_Claims_And_Procedure_Calls_Execute_Only_Once_For_The_Correct_Reviewer()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        var otherBatch = (await tracker.StartAsync(OtherReviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, OtherReviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, OtherReviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.TryBeginDispatchAsync(otherBatch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var attachedOtherBatch = await tracker.SetJobIdAsync(otherBatch.BatchId, "other-job");
        (await tracker.TryClaimAsync(otherBatch.BatchId, OtherReviewer, Guid.NewGuid(), DateTimeOffset.Now, "OTHER-job")).Should().BeFalse();
        (await tracker.GetByBatchIdAsync(otherBatch.BatchId)).Should().Be(attachedOtherBatch);
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);

        const string jobId = "fast-job";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<DecisionBatchStatus> AttachFromProducerAsync()
        {
            await using var connection = database.CreateConnection();
            await start.Task;
            return await new SqlDecisionBatchTracker(connection).SetJobIdAsync(batch.BatchId, jobId);
        }
        var attachment = AttachFromProducerAsync();
        var attempts = Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var connection = database.CreateConnection();
            await start.Task;
            return await new SqlDecisionBatchTracker(connection).TryClaimAsync(batch.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now, jobId);
        }).ToArray();
        start.SetResult();
        (await Task.WhenAll(attempts).WaitAsync(TestTimeout)).Count(claimed => claimed).Should().Be(1);
        (await attachment.WaitAsync(TestTimeout)).JobId.Should().Be(jobId);
        (await tracker.GetCurrentAsync(Reviewer))!.JobId.Should().Be(jobId);

        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, OtherReviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(otherBatch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Cancel after claim")).Should().BeFalse();
        (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.FailAsync(batch.BatchId, DateTimeOffset.Now, "Unconfirmed worker outcome")).Should().BeFalse();

        var beginProcessing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var connection = database.CreateConnection();
            await beginProcessing.Task;
            try
            {
                return await new SqlDecisionProcessingExecutor(connection).ExecuteAsync(batch.BatchId, Reviewer);
            }
            catch (SqlException ex) when (ex.Number == 51002)
            {
                return null;
            }
        }).ToArray();
        beginProcessing.SetResult();
        var summary = (await Task.WhenAll(executions).WaitAsync(TestTimeout)).OfType<DecisionProcessingSummary>().Should()
            .ContainSingle().Which;
        summary.TotalDecisions.Should().Be(2);
        summary.SucceededCount.Should().Be(1);
        summary.FailedCount.Should().Be(1);
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await tracker.FailAsync(batch.BatchId, DateTimeOffset.Now, "Lost successful acknowledgement")).Should().BeFalse();
        (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.SetJobIdAsync(batch.BatchId, jobId)).IsCompleted.Should().BeTrue();
        (await tracker.SetJobIdAsync(batch.BatchId, jobId)).JobId.Should().Be(jobId);
        await FluentActions.Awaiting(() => tracker.SetJobIdAsync(batch.BatchId, "different-job"))
            .Should().ThrowAsync<InvalidOperationException>();
        (await tracker.GetCurrentAsync(OtherReviewer))!.BatchId.Should().Be(otherBatch.BatchId);
        (await db.QueryAsync<int>("SELECT DISTINCT BatchId FROM BibDedupe.DecisionBatchResults")).Should().Equal(batch.BatchId);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue")).Should().Equal(50);
    }

    [DataTestMethod]
    [DataRow(BibDupePairAction.NotDuplicate, BibDupePairAction.KeepRight, false)]
    [DataRow(BibDupePairAction.Skip, BibDupePairAction.KeepLeft, true)]
    [DataRow(BibDupePairAction.KeepLeft, BibDupePairAction.NotDuplicate, true)]
    [DataRow(BibDupePairAction.KeepRight, BibDupePairAction.Skip, false)]
    public async Task A_Processed_Pair_Rejects_A_Conflicting_Decision_In_Another_Reviewers_Batch(
        BibDupePairAction firstAction, BibDupePairAction laterAction, bool reversePair)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", useRealNotDuplicate: true);
        await db.ExecuteAsync("INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1), (2, @OtherReviewer, 1);",
            new { Reviewer, OtherReviewer });
        var store = new SqlDecisionStore(db);
        var left = reversePair ? 20 : 10;
        var right = reversePair ? 10 : 20;
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, firstAction))).Should().BeTrue();
        (await store.TryAddAsync(OtherReviewer, CreateDecision(left, right, laterAction))).Should().BeTrue();
        (await store.TryAddAsync(OtherReviewer, CreateDecision(30, 40, BibDupePairAction.Skip))).Should().BeTrue();

        var first = await ClaimReviewBatchAsync(db, Reviewer);
        var later = await ClaimReviewBatchAsync(db, OtherReviewer);
        var executor = new SqlDecisionProcessingExecutor(db);
        (await executor.ExecuteAsync(first, Reviewer)).SucceededCount.Should().Be(1);
        var catalogEffects = (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id")).ToArray();

        var summary = await executor.ExecuteAsync(later, OtherReviewer);

        (summary.TotalDecisions, summary.SucceededCount, summary.FailedCount).Should().Be((2, 1, 1));
        (await db.QueryAsync<(int BatchId, int LeftBibId, int RightBibId, int ActionId, bool Succeeded)>("""
            SELECT BatchId, LeftBibId, RightBibId, ActionId, Succeeded
            FROM BibDedupe.DecisionBatchResults ORDER BY ResultId;
            """)).Should().Equal((first, 10, 20, (int)firstAction, true),
                (later, left, right, (int)laterAction, false), (later, 30, 40, (int)BibDupePairAction.Skip, true));
        (await db.QuerySingleAsync<string>("SELECT ErrorMessage FROM BibDedupe.DecisionBatchResults WHERE Succeeded = 0"))
            .Should().Be("This pair has already been processed.");
        (await db.QueryAsync<(string UserEmail, int ActionId)>("""
            SELECT UserEmail, ActionId FROM BibDedupe.PairDecisions ORDER BY KeptBibId;
            """)).Should().Equal((Reviewer, (int)firstAction), (OtherReviewer, (int)BibDupePairAction.Skip));
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id")).Should().Equal(catalogEffects);
        (await store.CountAsync(OtherReviewer)).Should().Be(0);
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Reversed_And_Overlapping_Pairs_Wait_Through_Reindex_And_Respect_An_Interrupted_Claim(bool interrupt, bool overlap)
    {
        const string independentReviewer = "independent@example.test";
        const string otherOverlapReviewer = "other-overlap@example.test";
        const string gateResource = "test-pause-reindex";
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var observer = database.CreateConnection();
        await CreateSchemaAsync(observer, "none");
        await observer.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1), (2, @OtherReviewer, 1);
            INSERT INTO BibDedupe.DecisionBatches
                (UserEmail, JobId, StartedAt, CompletedAt, FailedAt, ProcessingPairLowBibId, ProcessingPairHighBibId)
            VALUES
                (@IndependentReviewer, N'completed-history', SYSDATETIME(), SYSDATETIME(), NULL, 50, 60),
                (@IndependentReviewer, N'failed-history', SYSDATETIME(), NULL, SYSDATETIME(), 50, 60);
            """, new { Reviewer, OtherReviewer, IndependentReviewer = independentReviewer });
        await observer.ExecuteAsync("""
            ALTER PROCEDURE Polaris.IndexBib @Bib INT AS
            BEGIN
                DECLARE @Result int;
                EXEC @Result = sys.sp_getapplock @Resource = 'test-pause-reindex',
                    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 20000;
                IF @Result < 0 THROW 51103, 'The test reindex gate could not be opened.', 1;
                EXEC sys.sp_releaseapplock @Resource = 'test-pause-reindex', @LockOwner = 'Session';
                EXEC Polaris.RecordCatalogEffect 'IndexBib';
            END;
            """);
        var store = new SqlDecisionStore(observer);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();
        (await store.TryAddAsync(OtherReviewer, CreateDecision(overlap ? 30 : 20, 10, BibDupePairAction.KeepLeft))).Should().BeTrue();
        (await store.TryAddAsync(independentReviewer, CreateDecision(50, 60, BibDupePairAction.Skip))).Should().BeTrue();
        await using var trackerDb = database.CreateConnection();
        await trackerDb.OpenAsync();
        var tracker = new SqlDecisionBatchTracker(trackerDb);
        var firstQueue = await SqlTestDatabase.ReadQueueSnapshotAsync(observer, Reviewer);
        var first = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, firstQueue))!.BatchId;
        (await tracker.TryBeginDispatchAsync(first, DateTimeOffset.Now)).Should().BeTrue();
        var later = await ClaimReviewBatchAsync(observer, OtherReviewer);

        await using var firstDb = database.CreateConnection();
        await using var laterDb = database.CreateConnection();
        await firstDb.OpenAsync();
        await laterDb.OpenAsync();
        var observerSession = await observer.QuerySingleAsync<int>("SELECT @@SPID");
        var firstSession = await firstDb.QuerySingleAsync<int>("SELECT @@SPID");
        var laterSession = await laterDb.QuerySingleAsync<int>("SELECT @@SPID");
        (await observer.QuerySingleAsync<int>("""
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = @GateResource, @LockMode = 'Exclusive',
                @LockOwner = 'Session', @LockTimeout = 0;
            SELECT @Result;
            """, new { GateResource = gateResource })).Should().Be(0);

        var executor = new SqlDecisionProcessingExecutor(firstDb);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        if (!interrupt)
        {
            notifications.Setup(n => n.NotifyCompletedAsync(Reviewer,
                It.Is<DecisionProcessingSummary>(s => s.SucceededCount == 1), It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);
        }
        var worker = new DecisionProcessingJob(executor, tracker, notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        using var timeout = new CancellationTokenSource();
        var firstRun = worker.ExecuteAsync(first, Reviewer);
        Task<DecisionProcessingSummary>? laterRun = null;
        try
        {
            await SqlTestDatabase.WaitForBlockAsync(observer, firstSession, observerSession, waitTimeout: TestTimeout);
            (await observer.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 20"))
                .Should().Be(0);
            timeout.CancelAfter(TestTimeout);
            laterRun = new SqlDecisionProcessingExecutor(laterDb).ExecuteAsync(later, OtherReviewer, timeout.Token);
            await SqlTestDatabase.WaitForBlockAsync(observer, laterSession, firstSession);
            (await observer.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 10"))
                .Should().Be(1);
            if (overlap)
            {
                await AssertBibsUnlockedAsync(observer, 30);
            }
            (await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.PairDecisions")).Should().Be(0);
            (await ProcessReviewQueueAsync(observer, independentReviewer).WaitAsync(TimeSpan.FromSeconds(5)))
                .SucceededCount.Should().Be(1);
            if (interrupt)
            {
                await observer.ExecuteAsync($"KILL {firstSession}");
            }
        }
        finally
        {
            await observer.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource = @GateResource, @LockOwner = 'Session';",
                new { GateResource = gateResource });
        }

        if (interrupt)
        {
            var failure = await Assert.ThrowsExceptionAsync<SqlException>(() => firstRun.WaitAsync(TestTimeout));
            var active = (await tracker.GetCurrentAsync(Reviewer))!;
            active.BatchId.Should().Be(first);
            var diagnostic = active.FailureMessage;
            diagnostic.Should().NotBeNull().And.Contain("requires reconciliation").And.Contain(failure.Errors[0].Message);
            (await SqlTestDatabase.ReadQueueSnapshotAsync(observer, Reviewer)).Should().BeEquivalentTo(firstQueue);
            (await observer.QuerySingleAsync<(int LowBibId, int HighBibId)>("""
                SELECT ProcessingPairLowBibId, ProcessingPairHighBibId FROM BibDedupe.DecisionBatches
                WHERE BatchId = @first AND ExecutionStartedAt IS NOT NULL
                  AND ProcessingFinishedAt IS NULL AND ProcessingSucceeded IS NULL
                  AND CompletedAt IS NULL AND FailedAt IS NULL;
                """, new { first })).Should().Be((10, 20));
            await worker.ExecuteAsync(first, Reviewer).WaitAsync(TestTimeout);

            var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
            var submission = new DecisionSubmissionService(tracker, executor, jobs.Object,
                NullLogger<DecisionSubmissionService>.Instance);
            var controller = CreateDecisionsController(store, submission, historyService: new SqlDecisionBatchHistoryService(observer));
            await AssertRecoveryViewsAsync(controller, diagnostic!);
            (await controller.Submit(JsonSerializer.Serialize(firstQueue))).Should().BeOfType<ObjectResult>()
                .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            jobs.VerifyNoOtherCalls();
        }
        else
        {
            await firstRun.WaitAsync(TestTimeout);
            (await store.CountAsync(Reviewer)).Should().Be(0);
            notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
                It.Is<DecisionProcessingSummary>(s => s.SucceededCount == 1), It.IsAny<DateTimeOffset>()), Times.Once);
        }
        notifications.VerifyNoOtherCalls();

        var summary = await laterRun!;
        var laterSucceeded = overlap && !interrupt;
        (summary.TotalDecisions, summary.SucceededCount, summary.FailedCount).Should()
            .Be(laterSucceeded ? (1, 1, 0) : (1, 0, 1));
        (await observer.QuerySingleAsync<string?>("""
            SELECT ErrorMessage FROM BibDedupe.DecisionBatchResults WHERE BatchId = @later;
            """, new { later })).Should().Be(interrupt
                ? "A bibliographic record in this pair is awaiting recovery in another decision batch."
                : laterSucceeded ? null : "This pair has already been processed.");
        if (overlap && interrupt)
        {
            (await store.TryAddAsync(otherOverlapReviewer, CreateDecision(20, 40, BibDupePairAction.NotDuplicate))).Should().BeTrue();
            (await ProcessReviewQueueAsync(observer, otherOverlapReviewer)).FailedCount.Should().Be(1);
            (await observer.QuerySingleAsync<string>("""
                SELECT r.ErrorMessage FROM BibDedupe.DecisionBatchResults r
                JOIN BibDedupe.DecisionBatches b ON b.BatchId = r.BatchId WHERE b.UserEmail = @otherOverlapReviewer;
                """, new { otherOverlapReviewer })).Should().Contain("awaiting recovery");
        }
        (await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 20"))
            .Should().Be(0);
        (await observer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 10"))
            .Should().Be(laterSucceeded ? 0 : 1);
        var mergeOperations = new[] { "UnIndexBib", "Cat_ReassignBibRecordLinks", "IndexBib" };
        var expectedEffects = interrupt ? mergeOperations.Take(2)
            : laterSucceeded ? mergeOperations.Concat(mergeOperations) : mergeOperations;
        (await observer.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id")).Should().Equal(expectedEffects);
        var expectedHistory = new List<string>();
        if (!interrupt) expectedHistory.Add(Reviewer);
        if (laterSucceeded) expectedHistory.Add(OtherReviewer);
        expectedHistory.Add(independentReviewer);
        (await observer.QueryAsync<string>("SELECT UserEmail FROM BibDedupe.PairDecisions ORDER BY KeptBibId"))
            .Should().Equal(expectedHistory);
        await AssertBibsUnlockedAsync(observer, 10, 20, 30, 40, 50, 60);
    }

    [TestMethod]
    public async Task A_Failed_Second_Bib_Lock_Releases_The_First_Bib_Lock()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var observer = database.CreateConnection();
        await CreateSchemaAsync(observer, "none");
        (await new SqlDecisionStore(observer).TryAddAsync(Reviewer, CreateDecision(20, 10, BibDupePairAction.Skip))).Should().BeTrue();
        var batch = await ClaimReviewBatchAsync(observer, Reviewer);
        await using var worker = database.CreateConnection();
        await worker.OpenAsync();
        await worker.ExecuteAsync("SET DEADLOCK_PRIORITY LOW;");
        await observer.ExecuteAsync("SET DEADLOCK_PRIORITY HIGH;");
        var workerSession = await worker.QuerySingleAsync<int>("SELECT @@SPID;");
        var observerSession = await observer.QuerySingleAsync<int>("SELECT @@SPID;");
        const string lockBib = """
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive',
                @LockOwner = 'Session', @LockTimeout = 15000;
            SELECT @Result;
            """;
        (await observer.QuerySingleAsync<int>(lockBib, new { Resource = "BibDedupe.DecisionBib:20" })).Should().Be(0);

        using var timeout = new CancellationTokenSource(TestTimeout);
        var work = new SqlDecisionProcessingExecutor(worker).ExecuteAsync(batch, Reviewer, timeout.Token);
        try
        {
            await using (var monitor = database.CreateConnection())
            {
                await SqlTestDatabase.WaitForBlockAsync(monitor, workerSession, observerSession);
            }
            // The worker holds bib 10 while waiting for bib 20, so this request makes it the deadlock victim.
            (await observer.QuerySingleAsync<int>(lockBib, new { Resource = "BibDedupe.DecisionBib:10" })).Should().Be(1);
            var error = await Assert.ThrowsExceptionAsync<SqlException>(() => work);
            error.Number.Should().Be(51007);
            error.Message.Should().Contain("SQL result -3");
            worker.State.Should().Be(System.Data.ConnectionState.Open);
            (await observer.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults")).Should().Be(0);
        }
        finally
        {
            foreach (var bib in new[] { 10, 20 })
            {
                var resource = $"BibDedupe.DecisionBib:{bib}";
                await observer.ExecuteAsync("""
                    IF APPLOCK_MODE('public', @resource, 'Session') <> 'NoLock'
                        EXEC sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';
                    """, new { resource });
            }
        }
        await AssertBibsUnlockedAsync(observer, 10, 20);
    }

    private static async Task AssertBibsUnlockedAsync(SqlConnection observer, params int[] bibIds)
    {
        foreach (var bib in bibIds)
        {
            (await observer.QuerySingleAsync<int>("SELECT APPLOCK_TEST('public', @resource, 'Exclusive', 'Session');",
                new { resource = $"BibDedupe.DecisionBib:{bib}" })).Should().Be(1, $"bib {bib} should be unlocked");
        }
    }

    [TestMethod]
    public async Task Fatal_Sql_Error_After_One_Result_Leaves_The_Active_Batch_And_Does_Not_Replay()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        await db.ExecuteAsync("""
            CREATE TRIGGER BibDedupe.DenySecondResult ON BibDedupe.DecisionBatchResults AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE LeftBibId = 30)
                    THROW 51091, 'Synthetic second result failure.', 1;
            END;
            """);
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(db), tracker, notifications.Object,
            NullLogger<DecisionProcessingJob>.Instance);

        (await FluentActions.Awaiting(() => worker.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51091);
        await worker.ExecuteAsync(batch.BatchId, Reviewer);

        var blocked = (await tracker.GetCurrentAsync(Reviewer))!;
        blocked.BatchId.Should().Be(batch.BatchId);
        blocked.IsTerminal.Should().BeFalse();
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Cancel partial processing")).Should().BeFalse();
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionBatchResults")).Should().Equal(10);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId"))
            .Should().Equal(10, 30, 50);
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("UnIndexBib", "UnIndexBib", false, 51100, "merge catalog records")]
    [DataRow("Cat_ReassignBibRecordLinks", "UnIndexBib,IndexBib", false, 51100, "merge catalog records")]
    [DataRow("Cat_ReassignBibRecordLinks,IndexBib", "UnIndexBib,IndexBib", false, 51100, "merge catalog records")]
    [DataRow("IndexBib", "UnIndexBib,Cat_ReassignBibRecordLinks,IndexBib", false, 51100, "merge catalog records")]
    [DataRow("history", "UnIndexBib,Cat_ReassignBibRecordLinks,IndexBib", false, 51101, "write merge history")]
    [DataRow("result", "UnIndexBib,Cat_ReassignBibRecordLinks,IndexBib", true, 51102, "write batch result")]
    public async Task A_Catalog_Or_Followup_Write_Error_Preserves_The_Claim_Queue_And_Prior_Results(
        string fault, string catalogOperations, bool mergeHistoryWritten, int errorNumber, string operation)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, fault);
        await db.ExecuteAsync("""
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 3), (@Reviewer, 30, 40, 1), (@Reviewer, 50, 60, 3);
            """, new { Reviewer });

        if (fault == "history")
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.DenyMergeHistory ON BibDedupe.PairDecisions AFTER INSERT AS
                IF EXISTS (SELECT 1 FROM inserted WHERE KeptBibId = 30)
                    THROW 51101, 'Synthetic merge history failure.', 1;
                """);
        }
        else if (fault == "result")
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.DenyMergeResult ON BibDedupe.DecisionBatchResults AFTER INSERT AS
                IF EXISTS (SELECT 1 FROM inserted WHERE LeftBibId = 30)
                    THROW 51102, 'Synthetic merge result failure.', 1;
                """);
        }

        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var submission = new DecisionSubmissionService(tracker, executor, jobs.Object,
            NullLogger<DecisionSubmissionService>.Instance);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor, tracker, notifications.Object, NullLogger<DecisionProcessingJob>.Instance);

        var failure = await Assert.ThrowsExceptionAsync<SqlException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer));
        failure.Number.Should().Be(errorNumber);
        if (errorNumber == 51100)
        {
            failure.Message.Should().Contain(fault.Split(',')[0]);
        }

        var active = (await tracker.GetCurrentAsync(Reviewer))!;
        active.BatchId.Should().Be(batch.BatchId);
        active.ExecutionStartedAt.Should().NotBeNull();
        active.ProcessingFinishedAt.Should().NotBeNull();
        active.IsTerminal.Should().BeFalse();
        var originalMessage = failure.Errors[0].Message;
        var savedMessage = originalMessage[..Math.Min(originalMessage.Length, 150)];
        active.FailureMessage.Should().StartWith($"Batch {batch.BatchId}: {operation} for pair 30/40 (action 1)")
            .And.Contain(savedMessage);
        if (fault == "Cat_ReassignBibRecordLinks,IndexBib")
        {
            originalMessage.Length.Should().BeGreaterThan(1024);
            active.FailureMessage!.Length.Should().BeLessThanOrEqualTo(1024);
            active.FailureMessage.Should().Contain("Index restoration failed for surviving bib 30. Verify its index.")
                .And.Contain("Reindex SQL error 51100").And.Contain("Synthetic failure in IndexBib.")
                .And.Contain("Original SQL error 51100").And.Contain("Synthetic failure in Cat_ReassignBibRecordLinks.");
        }
        else
        {
            active.FailureMessage.Should().NotContain("Index restoration failed");
        }
        (await db.QuerySingleAsync<bool?>("SELECT ProcessingSucceeded FROM BibDedupe.DecisionBatches")).Should().BeNull();
        await using var observer = database.CreateConnection();
        await AssertBibsUnlockedAsync(observer, 30, 40);

        var blocked = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        blocked.Success.Should().BeFalse();
        blocked.BatchStatus!.BatchId.Should().Be(batch.BatchId);
        jobs.VerifyNoOtherCalls();
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Already claimed")).Should().BeFalse();
        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        (await Assert.ThrowsExceptionAsync<SqlException>(() => executor.ExecuteAsync(batch.BatchId, Reviewer)))
            .Number.Should().Be(51002);

        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal(catalogOperations.Split(','));
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId"))
            .Should().Equal(10, 30, 50);
        (await db.QueryAsync<(int LeftBibId, bool Succeeded)>("SELECT LeftBibId, Succeeded FROM BibDedupe.DecisionBatchResults"))
            .Should().Equal((10, true));
        (await db.QueryAsync<int>("SELECT KeptBibId FROM BibDedupe.PairDecisions ORDER BY KeptBibId"))
            .Should().Equal(mergeHistoryWritten ? new[] { 10, 30 } : new[] { 10 });
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task A_Merge_Rejected_Before_Catalog_Work_Allows_The_Next_Decision()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none");
        await db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 4), (@Reviewer, 30, 40, 3);
            """, new { Reviewer });
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();

        var summary = await new SqlDecisionProcessingExecutor(db).ExecuteAsync(batch.BatchId, Reviewer);

        summary.TotalDecisions.Should().Be(2);
        summary.FailedCount.Should().Be(1);
        summary.SucceededCount.Should().Be(1);
        (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects")).Should().Be(0);
        (await db.QueryAsync<(int LeftBibId, bool Succeeded)>(
            "SELECT LeftBibId, Succeeded FROM BibDedupe.DecisionBatchResults ORDER BY LeftBibId"))
            .Should().Equal((10, false), (30, true));
        (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionQueue")).Should().Be(0);
    }

    [DataTestMethod]
    [DataRow(0, 0, 4, false)]
    [DataRow(null, null, 4, false)]
    [DataRow(1, null, null, false)]
    [DataRow(null, 1, 4, false)]
    [DataRow(1, 1, null, false)]
    [DataRow(1, 0, 1, false)]
    [DataRow(0, 1, 1, false)]
    [DataRow(1, 0, null, true)]
    [DataRow(0, 1, 4, true)]
    public async Task Catalog_Deletion_Requires_Explicit_Flags_And_A_Matching_Catalog_State(
        int? deleted, int? marked, int? catalogStatus, bool confirmed)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none");
        await db.ExecuteAsync("""
            CREATE TABLE Polaris.DeletionOutcome (Deleted BIT, Marked BIT, StatusId INT);
            INSERT INTO Polaris.DeletionOutcome VALUES (@Deleted, @Marked, @CatalogStatus);
            INSERT INTO Polaris.PolarisUsers VALUES (1, @Reviewer, 1);
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 3), (@Reviewer, 30, 40, 1), (@Reviewer, 50, 60, 3);
            """, new { Deleted = deleted, Marked = marked, CatalogStatus = catalogStatus, Reviewer });
        await db.ExecuteAsync("""
            ALTER PROCEDURE Polaris.Cat_DeleteBibRecordProcessing
                @Delete INT, @Branch INT, @User INT, @Station INT, @Keep INT, @Unused INT,
                @Deleted BIT OUTPUT, @Marked BIT OUTPUT, @Widows NVARCHAR(MAX) OUTPUT AS
            BEGIN
                DECLARE @StatusId INT;
                SELECT @Deleted = Deleted, @Marked = Marked, @StatusId = StatusId FROM Polaris.DeletionOutcome;
                SET @Widows = NULL;
                IF @StatusId IS NULL
                    DELETE FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = @Delete;
                ELSE
                    UPDATE Polaris.BibliographicRecords SET RecordStatusID = @StatusId WHERE BibliographicRecordID = @Delete;
            END;
            """);

        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var executor = new SqlDecisionProcessingExecutor(db);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor, tracker, notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        const string losingRecordStatus = "SELECT RecordStatusID FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = 40";
        const string history = "SELECT KeptBibId FROM BibDedupe.PairDecisions ORDER BY KeptBibId";
        const string results = "SELECT LeftBibId, Succeeded FROM BibDedupe.DecisionBatchResults ORDER BY LeftBibId";

        if (confirmed)
        {
            notifications.Setup(n => n.NotifyCompletedAsync(Reviewer,
                It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 3 && s.SucceededCount == 3),
                It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);

            await worker.ExecuteAsync(batch.BatchId, Reviewer);

            (await tracker.GetByBatchIdAsync(batch.BatchId))!.CompletedAt.Should().NotBeNull();
            (await new SqlDecisionStore(db).CountAsync(Reviewer)).Should().Be(0);
            (await db.QuerySingleOrDefaultAsync<int?>(losingRecordStatus)).Should().Be(catalogStatus);
            (await db.QueryAsync<int>(history)).Should().Equal(10, 30, 50);
            (await db.QueryAsync<(int LeftBibId, bool Succeeded)>(results)).Should().Equal((10, true), (30, true), (50, true));
            notifications.Verify(n => n.NotifyCompletedAsync(Reviewer, It.IsAny<DecisionProcessingSummary>(),
                It.IsAny<DateTimeOffset>()), Times.Once);
            notifications.VerifyNoOtherCalls();
            return;
        }

        var error = await Assert.ThrowsExceptionAsync<SqlException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer));
        error.Number.Should().Be(51006);
        var state = (await tracker.GetCurrentAsync(Reviewer))!;
        state.BatchId.Should().Be(batch.BatchId);
        state.ExecutionStartedAt.Should().NotBeNull();
        state.IsTerminal.Should().BeFalse();
        state.ProcessingFinishedAt.Should().NotBeNull();
        state.FailureMessage.Should().Contain($"Batch {batch.BatchId}: merge catalog records for pair 30/40 (action 1)")
            .And.Contain($"recordDeleted={deleted?.ToString() ?? "NULL"}, recordMarkedForDeletion={marked?.ToString() ?? "NULL"}");
        (await db.QuerySingleAsync<bool?>("SELECT ProcessingSucceeded FROM BibDedupe.DecisionBatches")).Should().BeNull();
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Already claimed")).Should().BeFalse();

        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        (await Assert.ThrowsExceptionAsync<SqlException>(() => executor.ExecuteAsync(batch.BatchId, Reviewer)))
            .Number.Should().Be(51002);
        (await db.QueryAsync<string>("SELECT Operation FROM Polaris.CatalogEffects ORDER BY Id"))
            .Should().Equal("UnIndexBib", "IndexBib");
        (await db.QuerySingleAsync<int>(losingRecordStatus)).Should().Be(1);
        (await db.QueryAsync<int>(history)).Should().Equal(10);
        (await db.QueryAsync<(int LeftBibId, bool Succeeded)>(results)).Should().Equal((10, true));
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId")).Should().Equal(10, 30, 50);
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Lifecycle_And_Queue_Writes_Use_Explicit_Row_Counts(bool noCount)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await db.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        var store = new SqlDecisionStore(db);
        var decision = new PairDecision
        {
            Pair = new BibDupePair { LeftBibId = 10, RightBibId = 20 },
            Action = BibDupePairAction.NotDuplicate
        };
        (await store.TryAddAsync(Reviewer, decision)).Should().BeTrue();
        var version = await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue");
        decision.Action = BibDupePairAction.Skip;
        (await store.TryAddAsync(Reviewer, decision)).Should().BeFalse();
        (await db.QuerySingleAsync<int>("SELECT ActionId FROM BibDedupe.DecisionQueue")).Should().Be((int)BibDupePairAction.NotDuplicate);
        (await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue")).Should().Equal(version);
        (await store.UpdateAsync(Reviewer, decision, version)).Should().BeTrue();
        (await db.QuerySingleAsync<int>("SELECT ActionId FROM BibDedupe.DecisionQueue")).Should().Be((int)decision.Action);
        (await db.QuerySingleAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue")).Should().NotEqual(version);
        (await store.UpdateAsync(Reviewer, decision, version)).Should().BeFalse();

        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var enqueued = 0;
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns(() => $"job-{++enqueued}");
        var submission = new DecisionSubmissionService(tracker, executor, jobs.Object,
            NullLogger<DecisionSubmissionService>.Instance);
        var started = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        started.Success.Should().BeTrue();
        var batch = started.BatchStatus!;
        batch.JobId.Should().Be("job-1");
        (await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer))).Success.Should().BeFalse();
        enqueued.Should().Be(1);
        (await tracker.TryClaimAsync(batch.BatchId, OtherReviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeFalse();

        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        DecisionBatchStatus? notified = null;
        notifications.Setup(n => n.NotifyCompletedAsync(Reviewer,
                It.Is<DecisionProcessingSummary>(summary => summary.SucceededCount == 1), It.IsAny<DateTimeOffset>()))
            .Returns(async () => { notified = await tracker.GetByBatchIdAsync(batch.BatchId); });
        var worker = new DecisionProcessingJob(executor, tracker, notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        notified!.IsCompleted.Should().BeTrue();
        (await tracker.GetCurrentAsync(Reviewer)).Should().BeNull();
        (await store.CountAsync(Reviewer)).Should().Be(0);
        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer, It.IsAny<DecisionProcessingSummary>(),
            It.IsAny<DateTimeOffset>()), Times.Once);

        (await store.TryAddAsync(Reviewer, new PairDecision
        {
            Pair = new BibDupePair { LeftBibId = 30, RightBibId = 40 },
            Action = BibDupePairAction.Skip
        })).Should().BeTrue();
        var next = await submission.SubmitAsync(Reviewer, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        next.Success.Should().BeTrue();
        next.BatchStatus!.JobId.Should().Be("job-2");
        enqueued.Should().Be(2);
        notified = null;
        notifications.Setup(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Returns(async () => { notified = await tracker.GetByBatchIdAsync(next.BatchStatus.BatchId); });
        await WithQueueLockedAsync(database, db, async () =>
        {
            (await Assert.ThrowsExceptionAsync<SqlException>(() => worker.ExecuteAsync(next.BatchStatus.BatchId, Reviewer)))
                .Number.Should().Be(1222);
        });
        notified!.FailedAt.Should().NotBeNull();
        (await tracker.GetCurrentAsync(Reviewer)).Should().BeNull();
        (await store.CountAsync(Reviewer)).Should().Be(1);
        notifications.Verify(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()), Times.Once);
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(true, null)]
    [DataRow(false, " \t\u2003\r\n")]
    public async Task Recovery_Diagnostic_Writes_Are_Conditional_And_Bounded(bool noCount, string? existingMessage)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await db.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var tracker = new SqlDecisionBatchTracker(db);
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, snapshot))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var claimAttemptId = Guid.NewGuid();
        (await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, "Unclaimed.")).Should().BeFalse();
        (await tracker.TryClaimAsync(batch.BatchId, Reviewer, claimAttemptId, DateTimeOffset.Now, "recovery-job")).Should().BeTrue();
        await db.ExecuteAsync("UPDATE BibDedupe.DecisionBatches SET FailureMessage = @existingMessage WHERE BatchId = @BatchId",
            new { existingMessage, batch.BatchId });
        var claimed = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        claimed.JobId.Should().Be("recovery-job");
        var diagnostic = "Processing requires reconciliation. " + new string('a', 1100);

        (await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, Guid.NewGuid(), "Different claim.")).Should().BeFalse();
        (await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, diagnostic)).Should().BeTrue();
        (await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, "Overwriting diagnostic.")).Should().BeFalse();
        (await tracker.GetCurrentAsync(Reviewer)).Should().Be(claimed with { FailureMessage = diagnostic[..1024] });
    }

    [DataTestMethod]
    [DataRow("lost acknowledgement", null)]
    [DataRow("unsuccessful result", null)]
    [DataRow("write did not commit", null)]
    [DataRow("read failure", null)]
    [DataRow("different claim", null)]
    [DataRow("completed batch", null)]
    [DataRow("conflicting terminal timestamps", null)]
    [DataRow("notification failure", null)]
    [DataRow("lost acknowledgement", "2026-11-01T01:30:00.0012345-04:00", DisplayName = "Lost failure acknowledgement preserves the first fall-back instant")]
    [DataRow("unsuccessful result", "2026-11-01T01:30:00.0012345-05:00", DisplayName = "Unsuccessful failure result preserves the second fall-back instant")]
    public async Task Failure_Notification_Requires_A_Confirmed_Terminal_Failure(string fault, string? failureTime)
    {
        var clock = failureTime is null ? null : new FixedTimeProvider(DateTimeOffset.Parse(failureTime, CultureInfo.InvariantCulture));
        var attemptedAt = clock?.GetLocalNow();
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var queue = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var observer = new SqlDecisionBatchTracker(db);
        var batch = (await observer.StartAsync(Reviewer, DateTimeOffset.Now, queue))!;
        (await observer.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();

        await using var processingDb = database.CreateConnection();
        await processingDb.OpenAsync();
        var sqlExecutor = new SqlDecisionProcessingExecutor(processingDb);
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        SqlException? processingError = null;
        executor.Setup(e => e.ExecuteAsync(batch.BatchId, Reviewer, default)).Returns(async () =>
        {
            processingError = await Assert.ThrowsExceptionAsync<SqlException>(() => sqlExecutor.ExecuteAsync(batch.BatchId, Reviewer));
            processingError.Number.Should().Be(1222);
            throw processingError;
        });

        await using var trackingDb = database.CreateConnection();
        await trackingDb.OpenAsync();
        var trackingSession = await trackingDb.QuerySingleAsync<int>("SELECT @@SPID");
        var tracker = new SqlDecisionBatchTracker(trackingDb);
        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.TryClaimAsync(batch.BatchId, Reviewer, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<string?>()))
            .Returns<int, string, Guid, DateTimeOffset, string?>(tracker.TryClaimAsync);
        interrupted.Setup(t => t.GetSuccessfulProcessingAsync(batch.BatchId, Reviewer, It.IsAny<Guid>()))
            .Returns<int, string, Guid>(tracker.GetSuccessfulProcessingAsync);
        interrupted.Setup(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()))
            .Returns<int, Guid, string>(tracker.TryRecordRecoveryDiagnosticAsync);
        var readError = new InvalidOperationException("The terminal failure could not be read.");
        var read = interrupted.Setup(t => t.GetByBatchIdAsync(batch.BatchId));
        if (fault == "read failure")
        {
            read.ThrowsAsync(readError);
        }
        else
        {
            read.Returns<int>(tracker.GetByBatchIdAsync);
        }

        const string savedDiagnostic = "The pre-work failure was recorded.";
        var trackingError = new InvalidOperationException("The failure write could not be confirmed.");
        string? preWorkDiagnostic = null;
        interrupted.Setup(t => t.FailAsync(batch.BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Returns(async (int id, DateTimeOffset timestamp, string _) =>
            {
                preWorkDiagnostic = (await observer.GetByBatchIdAsync(id))!.FailureMessage;
                if (fault == "write did not commit")
                {
                    throw trackingError;
                }
                if (fault == "completed batch")
                {
                    await db.ExecuteAsync("""
                        UPDATE BibDedupe.DecisionBatches SET CompletedAt = ProcessingFinishedAt WHERE BatchId = @id;
                        """, new { id });
                    return false;
                }

                var savedAt = attemptedAt.HasValue ? timestamp : timestamp.AddSeconds(1);
                (await tracker.FailAsync(id, savedAt, savedDiagnostic)).Should().BeTrue();
                if (fault == "lost acknowledgement")
                {
                    await db.ExecuteAsync($"KILL {trackingSession}");
                    throw trackingError;
                }
                if (fault == "different claim")
                {
                    await db.ExecuteAsync("""
                        UPDATE BibDedupe.DecisionBatches SET ExecutionClaimAttemptId = NEWID() WHERE BatchId = @id;
                        """, new { id });
                }
                if (fault == "conflicting terminal timestamps")
                {
                    await db.ExecuteAsync("""
                        UPDATE BibDedupe.DecisionBatches SET CompletedAt = FailedAt WHERE BatchId = @id;
                        """, new { id });
                }
                return false;
            });

        var shouldNotify = fault is "lost acknowledgement" or "unsuccessful result" or "notification failure";
        var deliveryError = new InvalidOperationException("Failure notification delivery failed.");
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        if (shouldNotify)
        {
            notifications.Setup(n => n.NotifyFailedAsync(Reviewer, null, It.IsAny<DateTimeOffset>(), savedDiagnostic))
                .Returns(fault == "notification failure" ? Task.FromException(deliveryError) : Task.CompletedTask);
        }
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(executor.Object, interrupted.Object, notifications.Object, logger, clock);
        await WithQueueLockedAsync(database, processingDb, async () =>
        {
            (await Assert.ThrowsExceptionAsync<SqlException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer)))
                .Should().BeSameAs(processingError);
        });
        (await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)).SetEquals(queue).Should().BeTrue();
        var persisted = (await observer.GetByBatchIdAsync(batch.BatchId))!;
        if (fault == "write did not commit")
        {
            persisted.IsTerminal.Should().BeFalse();
            preWorkDiagnostic.Should().Contain("read the decision queue");
            persisted.FailureMessage.Should().Be(preWorkDiagnostic);
        }
        else
        {
            persisted.IsTerminal.Should().BeTrue();
            (await store.TryAddAsync(Reviewer, CreateDecision(30, 40, BibDupePairAction.Skip))).Should().BeTrue();
        }

        await trackingDb.CloseAsync();
        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        executor.Verify(e => e.ExecuteAsync(batch.BatchId, Reviewer, default), Times.Once);
        if (shouldNotify)
        {
            persisted.FailureMessage.Should().Be(savedDiagnostic);
            var persistedAt = persisted.FailedAt!.Value;
            if (attemptedAt is { } matchingTime)
            {
                persistedAt.DateTime.Should().Be(matchingTime.DateTime);
            }
            var expectedNotificationAt = attemptedAt ?? persistedAt;
            notifications.Verify(n => n.NotifyFailedAsync(Reviewer, null,
                It.Is<DateTimeOffset>(t => t.EqualsExact(expectedNotificationAt)), savedDiagnostic), Times.Once);
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning &&
                e.Message.Contains("Recovered failure", StringComparison.Ordinal));
        }
        if (fault == "read failure")
        {
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, readError) &&
                e.Message.Contains("Failed to read failure status", StringComparison.Ordinal));
        }
        if (fault == "notification failure")
        {
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, deliveryError));
        }
        notifications.VerifyNoOtherCalls();
        interrupted.Verify(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()),
            shouldNotify ? Times.Never() : Times.Once());
        (await observer.GetByBatchIdAsync(batch.BatchId)).Should().Be(persisted);
    }

    [TestMethod]
    public async Task A_Failed_Completion_Write_Records_Recovery_And_Preserves_The_Sql_Outcome()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        await db.ExecuteAsync("""
            CREATE TRIGGER BibDedupe.RejectCompletion ON BibDedupe.DecisionBatches AFTER UPDATE AS
            BEGIN
                IF UPDATE(CompletedAt) AND EXISTS (SELECT 1 FROM inserted WHERE CompletedAt IS NOT NULL)
                    THROW 51104, 'Synthetic completion write failure.', 1;
            END;
            """);
        var tracker = new SqlDecisionBatchTracker(db);
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, snapshot))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        await using var processingDb = database.CreateConnection();
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(processingDb), tracker,
            notifications.Object, NullLogger<DecisionProcessingJob>.Instance);

        (await Assert.ThrowsExceptionAsync<SqlException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer)))
            .Number.Should().Be(51104);
        var active = (await tracker.GetCurrentAsync(Reviewer))!;
        active.BatchId.Should().Be(batch.BatchId);
        active.ProcessingFinishedAt.Should().NotBeNull();
        active.FailureMessage.Should().Contain("Processing finished").And.Contain("Synthetic completion write failure.");
        (await db.QuerySingleAsync<bool?>("SELECT ProcessingSucceeded FROM BibDedupe.DecisionBatches")).Should().BeTrue();
        (await store.CountAsync(Reviewer)).Should().Be(0);

        await worker.ExecuteAsync(batch.BatchId, Reviewer);
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults")).Should().Be(1);
        notifications.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("read failure")]
    [DataRow("different claim")]
    [DataRow("terminal failure")]
    public async Task An_Unconfirmed_Completion_Propagates_The_Original_Error(string fault)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now,
            await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var interrupted = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        interrupted.Setup(t => t.TryClaimAsync(batch.BatchId, Reviewer, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<string?>()))
            .Returns<int, string, Guid, DateTimeOffset, string?>(tracker.TryClaimAsync);
        interrupted.Setup(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(), It.IsAny<string>()))
            .Returns<int, Guid, string>(tracker.TryRecordRecoveryDiagnosticAsync);

        var completionError = new InvalidOperationException("Synthetic completion acknowledgement failure.");
        var readError = new InvalidOperationException("Synthetic reconciliation read failure.");
        var differentClaim = Guid.NewGuid();
        const string terminalDiagnostic = "A terminal failure was already recorded.";
        interrupted.Setup(t => t.CompleteAsync(batch.BatchId, It.IsAny<DateTimeOffset>())).Returns(async () =>
        {
            if (fault == "different claim")
            {
                await db.ExecuteAsync("""
                    UPDATE BibDedupe.DecisionBatches
                    SET CompletedAt = ProcessingFinishedAt, ExecutionClaimAttemptId = @DifferentClaim WHERE BatchId = @BatchId;
                    """, new { batch.BatchId, DifferentClaim = differentClaim });
            }
            else if (fault == "terminal failure")
            {
                await db.ExecuteAsync("""
                    UPDATE BibDedupe.DecisionBatches SET CompletedAt = ProcessingFinishedAt,
                        FailedAt = ProcessingFinishedAt, FailureMessage = @Diagnostic WHERE BatchId = @BatchId;
                    """, new { batch.BatchId, Diagnostic = terminalDiagnostic });
            }

            throw completionError;
        });
        var read = interrupted.Setup(t => t.GetByBatchIdAsync(batch.BatchId));
        if (fault == "read failure")
        {
            read.ThrowsAsync(readError);
        }
        else
        {
            read.Returns<int>(tracker.GetByBatchIdAsync);
        }

        await using var processingDb = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(processingDb), interrupted.Object, notifications.Object, logger);
        (await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => worker.ExecuteAsync(batch.BatchId, Reviewer)))
            .Should().BeSameAs(completionError);

        interrupted.Verify(t => t.GetByBatchIdAsync(batch.BatchId), Times.Once);
        interrupted.Verify(t => t.TryRecordRecoveryDiagnosticAsync(batch.BatchId, It.IsAny<Guid>(),
            It.Is<string>(message => message.Contains(completionError.Message))), Times.Once);
        notifications.VerifyNoOtherCalls();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, completionError));
        var outcome = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        outcome.ProcessingFinishedAt.Should().NotBeNull();
        if (fault == "read failure")
        {
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, readError) &&
                e.Message.Contains("Failed to read completion status", StringComparison.Ordinal));
            outcome.IsTerminal.Should().BeFalse();
            outcome.FailureMessage.Should().Contain("Processing finished").And.Contain(completionError.Message);
        }
        else if (fault == "different claim")
        {
            outcome.ExecutionClaimAttemptId.Should().Be(differentClaim);
            outcome.CompletedAt.Should().NotBeNull();
            outcome.FailureMessage.Should().BeNull();
        }
        else
        {
            outcome.CompletedAt.Should().NotBeNull();
            outcome.FailedAt.Should().NotBeNull();
            outcome.FailureMessage.Should().Be(terminalDiagnostic);
        }
    }

    [DataTestMethod]
    [DataRow(false, "A submission is already in progress.")]
    [DataRow(true, "The queued decision changed or was removed. Refresh the review page and try again.")]
    public async Task ReReview_Conflicts_When_A_Batch_Claims_Or_Consumes_The_Queued_Decision(
        bool finishBatch, string expectedMessage)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await db.ExecuteAsync("""
            CREATE FUNCTION BibDedupe.GetDecisionQueue (@UserEmail NVARCHAR(256)) RETURNS TABLE AS RETURN
            SELECT LeftBibId, RightBibId, ActionId, QueueVersion, CAST(NULL AS INT) AS PrimaryMarcTomId,
                   NULL AS LeftTitle, NULL AS LeftAuthor, NULL AS RightTitle, NULL AS RightAuthor,
                   NULL AS TOM, NULL AS MatchesJson
            FROM BibDedupe.DecisionQueue WHERE UserEmail = @UserEmail;
            """);
        var sqlStore = new SqlDecisionStore(db);
        (await sqlStore.TryAddAsync(Reviewer, new PairDecision
        {
            Pair = new BibDupePair { LeftBibId = 10, RightBibId = 20 },
            Action = BibDupePairAction.Skip
        })).Should().BeTrue();
        var version = (await sqlStore.GetAsync(Reviewer, 10, 20))!.QueueVersion!;
        var updating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<IDecisionStore>(MockBehavior.Strict);
        store.Setup(s => s.UpdateAsync(Reviewer, It.IsAny<PairDecision>(), It.IsAny<byte[]>()))
            .Returns(async (string user, PairDecision decision, byte[] expectedVersion) =>
            {
                updating.SetResult();
                await resume.Task.WaitAsync(TestTimeout);
                return await sqlStore.UpdateAsync(user, decision, expectedVersion);
            });
        var currentPair = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        currentPair.Setup(s => s.ClearAsync(Reviewer)).Returns(Task.CompletedTask);
        var assignments = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        assignments.Setup(s => s.ReleaseAsync(Reviewer, 10, 20)).Returns(Task.CompletedTask);
        var navigation = new Mock<IPostDecisionNavigationService>();
        navigation.SetReturnsDefault(Task.FromResult(new PostDecisionNavigationResult()));
        var controller = CreateReviewController(Mock.Of<IBibDupePairRepository>(MockBehavior.Strict),
            store.Object, currentPair.Object, assignments.Object, navigation.Object);

        var request = controller.Resolve("KeepLeft", 10, 20, true, Convert.ToBase64String(version));
        IActionResult result;
        try
        {
            await updating.Task.WaitAsync(TestTimeout);
            await using var workerDb = database.CreateConnection();
            var tracker = new SqlDecisionBatchTracker(workerDb);
            var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
            (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
            (await tracker.TryClaimAsync(batch.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();
            if (finishBatch)
            {
                await new SqlDecisionProcessingExecutor(workerDb).ExecuteAsync(batch.BatchId, Reviewer);
                (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
            }
        }
        finally
        {
            resume.SetResult();
            result = await request.WaitAsync(TestTimeout);
        }

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value).Should().Be(expectedMessage);
        if (finishBatch)
        {
            (await sqlStore.CountAsync(Reviewer)).Should().Be(0);
            (await db.QuerySingleAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionBatchResults")).Should().Be(10);
        }
        else
        {
            (await sqlStore.GetAsync(Reviewer, 10, 20))!.Action.Should().Be(BibDupePairAction.Skip);
        }
        currentPair.VerifyAll();
        assignments.VerifyAll();
        navigation.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Stale_ReReview_Cannot_Recreate_A_Removed_Or_Consumed_Queue_Entry(bool consumeInBatch)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", includeReviewPairs: true);
        var repository = new BibDupePairRepository(db);
        var store = new SqlDecisionStore(db);
        var pair = (await repository.GetByBibIdsAsync(10, 20, Reviewer))!;
        (await store.TryAddAsync(Reviewer, new PairDecision { Pair = pair, Action = BibDupePairAction.KeepLeft })).Should().BeTrue();

        // While the queued row exists, this pair opens as a re-review.
        (await repository.GetByBibIdsAsync(10, 20, Reviewer)).Should().BeNull();
        var version = (await store.GetAsync(Reviewer, 10, 20))!.QueueVersion!;
        var assignments = new SqlPairAssignmentStore(db);
        await assignments.AssignAsync(Reviewer, 10, 20);
        var currentPair = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        currentPair.Setup(s => s.ClearAsync(Reviewer)).Returns(Task.CompletedTask);
        var controller = CreateReviewController(repository, store, currentPair.Object, assignments,
            Mock.Of<IPostDecisionNavigationService>(MockBehavior.Strict));

        if (consumeInBatch)
        {
            // The fixture lacks a Polaris reviewer, so the merge is rejected before catalog work.
            (await ProcessReviewQueueAsync(db)).FailedCount.Should().Be(1);
        }
        else
        {
            (await store.RemoveAsync(Reviewer, 10, 20, version)).Should().BeTrue();
        }

        var eligiblePair = await repository.GetByBibIdsAsync(10, 20, Reviewer);
        eligiblePair.Should().NotBeNull();
        var conflict = (await controller.Resolve("KeepRight", 10, 20, true, Convert.ToBase64String(version)))
            .Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        (await store.CountAsync(Reviewer)).Should().Be(0);
        (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.PairAssignments")).Should().Be(0);
        currentPair.Verify(s => s.ClearAsync(Reviewer), Times.Once);

        if (consumeInBatch)
        {
            (await store.TryAddAsync(Reviewer, new PairDecision { Pair = eligiblePair!, Action = BibDupePairAction.Skip })).Should().BeTrue();
            (await store.CountAsync(Reviewer)).Should().Be(1);
        }
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Initial_Review_Cannot_Overwrite_A_Concurrent_Decision(bool processDecision)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", includeReviewPairs: true);
        var repository = new BibDupePairRepository(db);
        var store = new SqlDecisionStore(db);
        var read = new TaskCompletionSource<BibDupePair>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedRepository = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        pausedRepository.Setup(r => r.GetByBibIdsAsync(10, 20, Reviewer, true)).Returns(async () =>
        {
            var pair = await repository.GetByBibIdsAsync(10, 20, Reviewer);
            Assert.IsNotNull(pair);
            read.SetResult(pair);
            await resume.Task.WaitAsync(TestTimeout);
            return pair;
        });
        var navigation = new Mock<IPostDecisionNavigationService>();
        navigation.SetReturnsDefault(Task.FromResult(new PostDecisionNavigationResult()));
        var controller = CreateReviewController(pausedRepository.Object, store, Mock.Of<ICurrentPairStore>(),
            new SqlPairAssignmentStore(db), navigation.Object);
        var request = controller.Resolve("KeepRight", 10, 20, false);
        IActionResult result;
        try
        {
            var pair = await read.Task.WaitAsync(TestTimeout);
            await using var workerDb = database.CreateConnection();
            (await new SqlDecisionStore(workerDb).TryAddAsync(Reviewer, new PairDecision { Pair = pair, Action = BibDupePairAction.Skip })).Should().BeTrue();
            if (processDecision)
            {
                (await ProcessReviewQueueAsync(workerDb)).SucceededCount.Should().Be(1);
            }
        }
        finally
        {
            resume.SetResult();
            result = await request.WaitAsync(TestTimeout);
        }

        result.Should().BeOfType<ConflictObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        if (processDecision)
        {
            (await store.CountAsync(Reviewer)).Should().Be(0);
            (await db.QueryAsync<(string UserEmail, int KeptBibId, int DeletedBibId, int ActionId)>(
                "SELECT UserEmail, KeptBibId, DeletedBibId, ActionId FROM BibDedupe.PairDecisions"))
                .Should().Equal((Reviewer, 10, 20, (int)BibDupePairAction.Skip));
        }
        else
        {
            (await store.GetAsync(Reviewer, 10, 20))!.Action.Should().Be(BibDupePairAction.Skip);
            (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.PairDecisions")).Should().Be(0);
        }
    }

    [DataTestMethod]
    [DataRow(true, BibDupePairAction.NotDuplicate, false)]
    [DataRow(true, BibDupePairAction.Skip, true)]
    [DataRow(false, BibDupePairAction.NotDuplicate, true)]
    public async Task ReReview_Requires_The_Originally_Rendered_Queue_Version(
        bool recreate, BibDupePairAction currentAction, bool noCount)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", includeReviewPairs: true);
        await db.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        var repository = new BibDupePairRepository(db);
        var store = new SqlDecisionStore(db);
        var navigation = new Mock<IPostDecisionNavigationService>();
        navigation.SetReturnsDefault(Task.FromResult(new PostDecisionNavigationResult()));
        var controller = CreateReviewController(repository, store, Mock.Of<ICurrentPairStore>(),
            new SqlPairAssignmentStore(db), navigation.Object);

        (await controller.Resolve("Skip", 10, 20, false)).Should().BeOfType<OkObjectResult>();
        var original = (await store.GetAsync(Reviewer, 10, 20))!;
        var oldVersion = Convert.ToBase64String(original.QueueVersion!);
        (await store.TryAddAsync(OtherReviewer, original)).Should().BeTrue();
        if (recreate)
        {
            (await store.RemoveAsync(Reviewer, 10, 20, original.QueueVersion!)).Should().BeTrue();
            (await controller.Resolve(currentAction.ToString(), 10, 20, false)).Should().BeOfType<OkObjectResult>();
        }
        else
        {
            (await controller.Resolve(currentAction.ToString(), 10, 20, true, oldVersion)).Should().BeOfType<OkObjectResult>();
        }

        var current = (await store.GetAsync(Reviewer, 10, 20))!;
        current.Action.Should().Be(currentAction);
        current.QueueVersion.Should().NotEqual(original.QueueVersion);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var conflict = (await controller.Resolve("KeepRight", 10, 20, true, oldVersion))
                .Should().BeOfType<ConflictObjectResult>().Subject;
            conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value)
                .Should().Be("The queued decision changed or was removed. Refresh the review page and try again.");
            var unchanged = (await store.GetAsync(Reviewer, 10, 20))!;
            unchanged.Action.Should().Be(currentAction);
            unchanged.QueueVersion.Should().Equal(current.QueueVersion);
        }

        (await controller.Resolve(currentAction.ToString(), 10, 20, true, Convert.ToBase64String(current.QueueVersion!)))
            .Should().BeOfType<OkObjectResult>();
        (await store.GetAsync(Reviewer, 10, 20))!.QueueVersion.Should().NotEqual(current.QueueVersion);
        (await store.GetAsync(OtherReviewer, 10, 20))!.Action.Should().Be(BibDupePairAction.Skip);
    }

    private static ReviewController CreateReviewController(IBibDupePairRepository repository, IDecisionStore store,
        ICurrentPairStore currentPair, IPairAssignmentStore assignments, IPostDecisionNavigationService navigation) =>
        new(repository, store, currentPair, assignments, Mock.Of<IReviewPageService>(MockBehavior.Strict), navigation)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Email, Reviewer) }, "test"))
                }
            }
        };

    [DataTestMethod]
    [DataRow(60, true, BibDupePairAction.KeepLeft)]
    [DataRow(70, true, BibDupePairAction.KeepLeft)]
    [DataRow(60, false, BibDupePairAction.KeepRight)]
    [DataRow(70, false, BibDupePairAction.KeepRight)]
    public async Task Unavailable_Bibs_Disappear_From_Review_But_Stay_In_The_Queue(
        int unavailableBib, bool retained, BibDupePairAction queuedAction)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none", includeReviewPairs: true);
        await db.ExecuteAsync("""
            INSERT INTO BibDedupe.Pairs(PrimaryMARCTOMID, LeftBibId, RightBibId) VALUES (1, 60, 70), (1, 80, 90);
            INSERT INTO BibDedupe.PairMatches (PairId, MatchType, MatchValue)
            SELECT PairId, N'ISBN', N'1234' FROM BibDedupe.Pairs WHERE LeftBibId = 80;
            """);
        var repository = new BibDupePairRepository(db);
        (await repository.GetByBibIdsAsync(60, 70, Reviewer)).Should().NotBeNull();
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(60, 70, queuedAction))).Should().BeTrue();
        (await store.TryAddAsync(Reviewer, CreateDecision(80, 90, BibDupePairAction.Skip))).Should().BeTrue();
        (await store.TryAddAsync(OtherReviewer, CreateDecision(60, 70, queuedAction))).Should().BeTrue();
        var displayedVersion = (await store.GetAsync(OtherReviewer, 60, 70))!.QueueVersion!;

        if (retained && unavailableBib == 60)
        {
            const string preparer = "preparer@example.test";
            await db.ExecuteAsync("INSERT INTO Polaris.PolarisUsers VALUES (1, @preparer, 1);", new { preparer });
            await db.ExecuteAsync("""
                ALTER PROCEDURE Polaris.Cat_DeleteBibRecordProcessing
                    @Delete INT, @Branch INT, @User INT, @Station INT, @Keep INT, @Unused INT,
                    @Deleted BIT OUTPUT, @Marked BIT OUTPUT, @Widows NVARCHAR(MAX) OUTPUT AS
                BEGIN
                    UPDATE Polaris.BibliographicRecords SET RecordStatusID = 4 WHERE BibliographicRecordID = @Delete;
                    SET @Deleted = 0;
                    SET @Marked = 1;
                END;
                """);
            (await store.TryAddAsync(preparer, CreateDecision(50, 60, BibDupePairAction.KeepLeft))).Should().BeTrue();
            (await ProcessReviewQueueAsync(db, preparer)).SucceededCount.Should().Be(1);
        }
        else
        {
            await db.ExecuteAsync(retained
                    ? "UPDATE Polaris.BibliographicRecords SET RecordStatusID = 4 WHERE BibliographicRecordID = @unavailableBib"
                    : "DELETE FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = @unavailableBib",
                new { unavailableBib });
        }

        (await repository.GetByBibIdsAsync(60, 70)).Should().BeNull();
        (await repository.GetAsync()).Should().Contain(p => p.LeftBibId == 80 && p.RightBibId == 90)
            .And.NotContain(p => p.LeftBibId == 60 && p.RightBibId == 70);
        var items = (await store.GetAllAsync(Reviewer)).OrderBy(d => d.Pair.LeftBibId).ToArray();
        items.Should().HaveCount(2);
        items[0].CatalogDetailsAvailable.Should().BeFalse();
        items[0].Action.Should().Be(queuedAction);
        items[0].QueueVersion.Should().HaveCount(8);
        items[1].CatalogDetailsAvailable.Should().BeTrue();
        items[1].Pair.LeftTitle.Should().Be("Bib 80");
        items[1].Pair.RightAuthor.Should().Be("Author");
        items[1].Pair.TOM.Should().Be("Book");
        items[1].Pair.Matches.Single().MatchValue.Should().Be("1234");
        DecisionSummary.From(items).Total.Should().Be(2);
        var unavailable = (await store.GetAsync(OtherReviewer, 60, 70))!;
        unavailable.CatalogDetailsAvailable.Should().BeFalse();
        unavailable.QueueVersion.Should().Equal(displayedVersion);
        (await store.GetAllAsync(OtherReviewer)).Should().ContainSingle();
        var page = new ReviewPageService(Mock.Of<IRecordLoader>(MockBehavior.Strict), repository, store,
            Mock.Of<INextPairResolver>(MockBehavior.Strict), Mock.Of<IBibliographicLinkBuilder>(MockBehavior.Strict),
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        (await page.BuildAsync(OtherReviewer, 60, 70)).Should().BeNull();
        var remove = CreateDecisionsController(store, Mock.Of<IDecisionSubmissionService>(MockBehavior.Strict), OtherReviewer);
        var response = (await remove.Remove(60, 70, Convert.ToBase64String(displayedVersion))).Should().BeOfType<OkObjectResult>().Subject;
        JsonSerializer.SerializeToElement(response.Value).GetProperty("pendingCount").GetInt32().Should().Be(0);
        (await store.CountAsync(OtherReviewer)).Should().Be(0);

        var effectsBefore = await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects;");
        var result = await ProcessReviewQueueAsync(db);
        (result.TotalDecisions, result.SucceededCount, result.FailedCount).Should().Be((2, 1, 1));
        (await db.QuerySingleAsync<string>("SELECT ErrorMessage FROM BibDedupe.DecisionBatchResults WHERE LeftBibId = 60"))
            .Should().Contain("must exist and have Final status");
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects;")).Should().Be(effectsBefore);
        (await db.QueryAsync<int>("SELECT KeptBibId FROM BibDedupe.PairDecisions WHERE UserEmail = @Reviewer", new { Reviewer }))
            .Should().Equal(80);
    }

    [DataTestMethod]
    [DataRow("unchanged", false)]
    [DataRow("reverse action", true)]
    [DataRow("exchange actions", false)]
    [DataRow("add", true)]
    [DataRow("remove", false)]
    [DataRow("recreate", true)]
    public async Task Decisions_Submit_And_Remove_Require_The_Displayed_Queue(string change, bool noCount)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, includeReviewPairs: true);
        await db.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();
        (await store.TryAddAsync(Reviewer, CreateDecision(30, 40, BibDupePairAction.KeepRight))).Should().BeTrue();
        (await store.TryAddAsync(Reviewer, CreateDecision(50, 60, BibDupePairAction.Skip))).Should().BeTrue();
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns("test-job");
        var tracker = new SqlDecisionBatchTracker(db);
        var controller = CreateDecisionsController(store, new DecisionSubmissionService(tracker,
            new SqlDecisionProcessingExecutor(db), jobs.Object, NullLogger<DecisionSubmissionService>.Instance));
        var displayed = await ReadDisplayedQueueAsync(controller);
        var first = displayed.Single(d => d.Pair.LeftBibId == 10);
        switch (change)
        {
            case "reverse action":
            case "exchange actions":
                (await store.UpdateAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.KeepRight), first.QueueVersion!))
                    .Should().BeTrue();
                if (change == "exchange actions")
                {
                    var second = displayed.Single(d => d.Pair.LeftBibId == 30);
                    (await store.UpdateAsync(Reviewer, CreateDecision(30, 40, BibDupePairAction.KeepLeft), second.QueueVersion!))
                        .Should().BeTrue();
                }
                break;
            case "add":
                (await store.TryAddAsync(Reviewer, CreateDecision(80, 90, BibDupePairAction.Skip))).Should().BeTrue();
                break;
            case "remove":
            case "recreate":
                (await store.RemoveAsync(Reviewer, 10, 20, first.QueueVersion!)).Should().BeTrue();
                if (change == "recreate")
                {
                    (await store.TryAddAsync(Reviewer, first)).Should().BeTrue();
                }
                break;
        }

        if (change != "unchanged")
        {
            var stale = (await controller.Submit(SerializeSnapshot(displayed))).Should().BeOfType<ObjectResult>().Subject;
            stale.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            JsonSerializer.SerializeToElement(stale.Value).GetProperty("error").GetString().Should().Contain("Refresh");
            (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatches;")).Should().Be(0);
            jobs.VerifyNoOtherCalls();
            if (change != "add")
            {
                var remove = (await controller.Remove(10, 20, Convert.ToBase64String(first.QueueVersion!)))
                    .Should().BeOfType<ObjectResult>().Subject;
                remove.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            }

            displayed = await ReadDisplayedQueueAsync(controller);
            if (change == "exchange actions")
            {
                DecisionSummary.From(displayed).KeepLeft.Should().Be(1);
                DecisionSummary.From(displayed).KeepRight.Should().Be(1);
            }
            var removed = displayed.Single(d => d.Pair.LeftBibId == 30);
            var response = (await controller.Remove(30, 40, Convert.ToBase64String(removed.QueueVersion!))).Should().BeOfType<OkObjectResult>().Subject;
            displayed = displayed.Where(d => d != removed).ToArray();
            JsonSerializer.SerializeToElement(response.Value).GetProperty("pendingCount").GetInt32().Should().Be(displayed.Count);
        }

        (await controller.Submit(SerializeSnapshot(displayed))).Should().BeOfType<OkObjectResult>();
        (await tracker.GetCurrentAsync(Reviewer))!.JobId.Should().Be("test-job");
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>()), Times.Once);
        (await store.CountAsync(Reviewer)).Should().Be(displayed.Count);
    }

    [TestMethod]
    public async Task An_Eligibility_Read_Error_Leaves_The_Batch_Active()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, "none");
        await db.ExecuteAsync("EXEC sys.sp_rename 'Polaris.BibliographicRecords', 'BibliographicRecordsFixture';");
        await db.ExecuteAsync("""
            CREATE VIEW Polaris.BibliographicRecords AS
            SELECT BibliographicRecordID, CONVERT(int, BrowseTitle) AS RecordStatusID
            FROM Polaris.BibliographicRecordsFixture;
            """);
        var store = new SqlDecisionStore(db);
        (await store.TryAddAsync(Reviewer, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();
        var batch = await ClaimReviewBatchAsync(db, Reviewer);

        var error = await Assert.ThrowsExceptionAsync<SqlException>(
            () => new SqlDecisionProcessingExecutor(db).ExecuteAsync(batch, Reviewer));
        error.Number.Should().Be(245);
        var tracker = new SqlDecisionBatchTracker(db);
        (await tracker.GetCurrentAsync(Reviewer))!.BatchId.Should().Be(batch);
        (await tracker.FailAsync(batch, DateTimeOffset.Now, "Unexpected read failure")).Should().BeFalse();
        (await store.CountAsync(Reviewer)).Should().Be(1);
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults;")).Should().Be(0);
        (await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM Polaris.CatalogEffects;")).Should().Be(0);
        var history = (await new SqlDecisionBatchHistoryService(db).GetHistoryAsync(Reviewer)).Single();
        history.AwaitingRecovery.Should().BeTrue();
        history.FailureMessage.Should().Contain("check bibliographic record eligibility");
        await using var observer = database.CreateConnection();
        await AssertBibsUnlockedAsync(observer, 10, 20);
    }

    [TestMethod]
    public async Task Batch_History_And_Decisions_Reflect_Durable_Processing_And_Final_Status()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db, includeReviewPairs: true);
        await AddDecisionsAsync(db);
        var batchId = await ClaimReviewBatchAsync(db, Reviewer);
        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var submission = new DecisionSubmissionService(tracker, executor, jobs.Object, NullLogger<DecisionSubmissionService>.Instance);
        var historyService = new SqlDecisionBatchHistoryService(db);
        var controller = CreateDecisionsController(new SqlDecisionStore(db), submission, historyService: historyService);

        var runningPage = await DecisionViewRenderer.RenderAsync("Batches", ((ViewResult)await controller.Batches()).Model!);
        runningPage.QuerySelector(".card-header .badge")!.TextContent.Should().Be("In progress");
        runningPage.Body!.TextContent.Should().Contain("Results will appear here once processing begins.");
        var runningDecisions = await DecisionViewRenderer.RenderAsync("Index", ((ViewResult)await controller.Index()).Model!);
        runningDecisions.QuerySelector("[role=status]")!.TextContent.Should().Contain("picked up for processing");
        runningDecisions.QuerySelector("#submit-decisions").Should().BeNull();

        await executor.ExecuteAsync(batchId, Reviewer);
        var finished = (await tracker.GetByBatchIdAsync(batchId))!;
        finished.ProcessingFinishedAt.Should().NotBeNull();
        var finishedDecisions = await DecisionViewRenderer.RenderAsync("Index", ((ViewResult)await controller.Index()).Model!);
        finishedDecisions.QuerySelector("[role=status]")!.TextContent.Should().Contain("awaiting a final status");
        finishedDecisions.QuerySelector("#submit-decisions").Should().BeNull();
        ((ObjectResult)await controller.Submit("[]")).StatusCode.Should().Be(StatusCodes.Status409Conflict);
        jobs.VerifyNoOtherCalls();

        var finishedView = (ViewResult)await controller.Batches();
        var mappedBatch = ((DecisionBatchHistoryViewModel)finishedView.Model!).Batches.Single();
        mappedBatch.ProcessingFinishedAt!.Value.EqualsExact(finished.ProcessingFinishedAt!.Value).Should().BeTrue();
        var finishedPage = await DecisionViewRenderer.RenderAsync("Batches", finishedView.Model!);
        var header = finishedPage.QuerySelector(".card-header")!;
        header.QuerySelector(".badge")!.TextContent.Should().Be("Awaiting final status",
            "SQL recorded ProcessingFinishedAt and Decisions shows the batch is awaiting a final status");
        header.TextContent.Should().NotContain("| Completed").And.NotContain("| Failed");
        finishedPage.QuerySelector(".batch-summary")!.TextContent.Should().Contain("Total 2").And.Contain("Succeeded 1")
            .And.Contain("Failed 1").And.Contain("remains active until its final status is recorded");
        finishedPage.Body!.TextContent.Should().NotContain("Results will appear here").And.NotContain("so far");
        finishedPage.QuerySelectorAll(".batch-history-table tbody tr").Should().HaveCount(2);

        const string diagnostic = "The worker could not confirm the final status.";
        (await tracker.TryRecordRecoveryDiagnosticAsync(batchId, finished.ExecutionClaimAttemptId!.Value, diagnostic)).Should().BeTrue();
        await AssertRecoveryViewsAsync(controller, diagnostic);
        (await tracker.CompleteAsync(batchId, DateTimeOffset.Now)).Should().BeTrue();
        await db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, ProcessingFinishedAt, CompletedAt, FailedAt, FailureMessage)
            VALUES (@Reviewer, '', DATEADD(day, -1, @At), @At, @At, NULL, NULL),
                   (@Reviewer, '', DATEADD(day, -2, @At), @At, @At, @At, 'Terminal failure.');
            """, new { Reviewer, At = finished.StartedAt.LocalDateTime });

        var terminalPage = await DecisionViewRenderer.RenderAsync("Batches", ((ViewResult)await controller.Batches()).Model!);
        var cards = terminalPage.QuerySelectorAll("section.card");
        cards.Select(c => c.QuerySelector(".card-header .badge")!.TextContent).Should().Equal("Completed", "Completed", "Failed");
        cards[0].QuerySelector(".batch-details")!.TextContent.Should().Contain("Recovery note").And.Contain(diagnostic);
        cards[0].QuerySelector(".batch-summary")!.TextContent.Should().NotContain(diagnostic);
        cards[1].TextContent.Should().NotContain("Recovery note");
        cards[2].QuerySelector(".card-header")!.TextContent.Should().Contain("| Failed").And.NotContain("| Completed");
        cards[2].QuerySelector(".alert-danger")!.TextContent.Should().Contain("Terminal failure.");
        var terminalDecisions = await DecisionViewRenderer.RenderAsync("Index", ((ViewResult)await controller.Index()).Model!);
        terminalDecisions.QuerySelector("[role=status]").Should().BeNull();
        terminalDecisions.QuerySelector("#submit-decisions").Should().NotBeNull();
    }

    private static async Task AssertRecoveryViewsAsync(DecisionsController controller, string diagnostic)
    {
        var decisions = (ViewResult)await controller.Index();
        var decisionsPage = await DecisionViewRenderer.RenderAsync("Index", decisions.Model!);
        decisionsPage.QuerySelector("[role=status]")!.TextContent.Should().Contain("Awaiting recovery.");
        decisionsPage.QuerySelector("#submit-decisions").Should().BeNull();

        var history = (ViewResult)await controller.Batches();
        var historyPage = await DecisionViewRenderer.RenderAsync("Batches", history.Model!);
        historyPage.QuerySelector(".card-header .badge")!.TextContent.Should().Be("Awaiting recovery");
        historyPage.QuerySelector(".batch-details")!.TextContent.Should().Contain(diagnostic);
    }

    private static DecisionsController CreateDecisionsController(IDecisionStore store, IDecisionSubmissionService submission,
        string reviewer = Reviewer, IDecisionBatchHistoryService? historyService = null)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, reviewer)], "test"))
        };
        context.Request.Headers.XRequestedWith = "XMLHttpRequest";
        return new DecisionsController(store, submission, historyService ?? Mock.Of<IDecisionBatchHistoryService>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static async Task<IReadOnlyList<PairDecision>> ReadDisplayedQueueAsync(DecisionsController controller) =>
        ((DecisionIndexViewModel)((ViewResult)await controller.Index()).Model!).Decisions;

    private static string SerializeSnapshot(IEnumerable<PairDecision> displayed) => JsonSerializer.Serialize(displayed.Select(d =>
        DecisionQueueSnapshot.Entry(d.Pair.LeftBibId, d.Pair.RightBibId, d.QueueVersion!)));

    private static async Task<int> ClaimReviewBatchAsync(SqlConnection db, string reviewer)
    {
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, reviewer)))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();
        return batch.BatchId;
    }

    private static async Task<DecisionProcessingSummary> ProcessReviewQueueAsync(SqlConnection db, string reviewer = Reviewer)
    {
        var batchId = await ClaimReviewBatchAsync(db, reviewer);
        var summary = await new SqlDecisionProcessingExecutor(db).ExecuteAsync(batchId, reviewer);
        (await new SqlDecisionBatchTracker(db).CompleteAsync(batchId, DateTimeOffset.Now)).Should().BeTrue();
        return summary;
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cancellation_And_Manual_Recovery_Use_The_Applications_Local_Time(bool failed)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        var tracker = new SqlDecisionBatchTracker(db);
        var before = DateTime.Now.AddSeconds(-5);
        var canceled = (await tracker.StartAsync(OtherReviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, OtherReviewer)))!;
        (await tracker.CancelUnclaimedAsync(canceled.BatchId, "Synthetic cancellation")).Should().BeTrue();
        var recovered = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)))!;
        (await tracker.TryBeginDispatchAsync(recovered.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(recovered.BatchId, Reviewer, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();
        var executor = new SqlDecisionProcessingExecutor(db);
        if (failed)
        {
            await WithQueueLockedAsync(database, db, async () =>
            {
                (await Assert.ThrowsExceptionAsync<SqlException>(() => executor.ExecuteAsync(recovered.BatchId, Reviewer)))
                    .Number.Should().Be(1222);
            });
        }
        else
        {
            await executor.ExecuteAsync(recovered.BatchId, Reviewer);
        }

        var outcome = (await tracker.GetByBatchIdAsync(recovered.BatchId))!;
        var processingStartedAt = await db.QuerySingleAsync<DateTime>(
            "SELECT ProcessingStartedAt FROM BibDedupe.DecisionBatches WHERE BatchId = @BatchId", new { recovered.BatchId });
        var history = new SqlDecisionBatchHistoryService(db);
        var canceledAt = (await history.GetHistoryAsync(OtherReviewer)).Single().FailedAt!.Value;
        var after = DateTime.Now.AddSeconds(5);
        foreach (var time in new[] { canceledAt.LocalDateTime, processingStartedAt, outcome.ProcessingFinishedAt!.Value.LocalDateTime })
        {
            time.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        }

        var changed = await db.QuerySingleAsync<int>(failed ? """
            UPDATE BibDedupe.DecisionBatches SET FailedAt = ProcessingFinishedAt
            WHERE BatchId = @BatchId AND UserEmail = @Reviewer AND CompletedAt IS NULL AND FailedAt IS NULL
              AND ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 0;
            SELECT @@ROWCOUNT;
            """ : """
            UPDATE BibDedupe.DecisionBatches SET CompletedAt = ProcessingFinishedAt
            WHERE BatchId = @BatchId AND UserEmail = @Reviewer AND CompletedAt IS NULL AND FailedAt IS NULL
              AND ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 1;
            SELECT @@ROWCOUNT;
            """, new { recovered.BatchId, Reviewer });
        changed.Should().Be(1);
        var terminal = (await history.GetHistoryAsync(Reviewer)).Single();
        (failed ? terminal.FailedAt : terminal.CompletedAt).Should().Be(outcome.ProcessingFinishedAt);
        if (failed)
        {
            terminal.Results.Should().BeEmpty();
        }
        else
        {
            terminal.Results.Should().HaveCount(2)
                .And.OnlyContain(r => r.ProcessedAt.LocalDateTime >= before && r.ProcessedAt.LocalDateTime <= after);
        }

        var easternTimes = await db.QueryAsync<DateTime>("""
            SELECT CONVERT(DATETIME2, CONVERT(DATETIMEOFFSET, UtcInstant) AT TIME ZONE 'Eastern Standard Time')
            FROM (VALUES ('2026-01-15T17:00:00+00:00'), ('2026-07-15T16:00:00+00:00')) instants(UtcInstant)
            ORDER BY UtcInstant;
            """);
        easternTimes.Should().Equal(new DateTime(2026, 1, 15, 12, 0, 0), new DateTime(2026, 7, 15, 12, 0, 0));
    }

    private sealed class FixedTimeProvider(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant.ToUniversalTime();
    }

    private sealed class DiagnosticObserver<T>(Action<T> observe) : IObserver<T>
    {
        public void OnNext(T value) => observe(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private static async Task WithQueueLockedAsync(SqlTestDatabase database, SqlConnection db, Func<Task> run)
    {
        await using var blocker = database.CreateConnection();
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync("UPDATE BibDedupe.DecisionQueue WITH (TABLOCKX) SET ActionId = ActionId;",
            transaction: transaction);
        await db.ExecuteAsync("SET LOCK_TIMEOUT 0;");
        try
        {
            await run();
        }
        finally
        {
            await transaction.RollbackAsync();
            await db.ExecuteAsync("SET LOCK_TIMEOUT -1;");
        }
    }

    private static async Task CreateSchemaAsync(SqlConnection db, string? catalogFaults = null,
        bool includeReviewPairs = false, bool useRealNotDuplicate = false, bool pauseProcessingReply = false)
    {
        await db.OpenAsync();
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "BibDedupe_Initialize.sql"));
        var batches = Regex.Split(script, @"(?im)^\s*GO\s*$");
        await db.ExecuteAsync(batches[0].Replace(":ON ERROR EXIT", string.Empty));
        await db.ExecuteAsync("CREATE SCHEMA BibDedupe;");
        await CreateSyntheticCatalogAsync(db, catalogFaults ?? "");
        foreach (var declaration in new[]
        {
            "CREATE TABLE BibDedupe.Actions", "MERGE BibDedupe.Actions AS target", "CREATE TABLE BibDedupe.PairDecisions",
            "CREATE TABLE BibDedupe.DecisionQueue", "CREATE TABLE BibDedupe.DecisionBatches",
            "CREATE TABLE BibDedupe.DeletionReviewFlags", "CREATE OR ALTER FUNCTION BibDedupe.GetValidPairActions",
            "CREATE TABLE BibDedupe.DecisionBatchResults", "CREATE OR ALTER PROCEDURE BibDedupe.Skip",
            "CREATE OR ALTER PROCEDURE BibDedupe.CancelUnclaimedDecisionBatch",
            "CREATE OR ALTER PROCEDURE BibDedupe.ProcessDecisionBatch"
        })
        {
            var batch = batches.Single(batch => batch.Contains(declaration, StringComparison.Ordinal));
            if (pauseProcessingReply && declaration == "CREATE OR ALTER PROCEDURE BibDedupe.ProcessDecisionBatch")
            {
                batch = batch.Replace("SET @TotalDecisions = @Total;", $"""
                    EXEC @LockResult = sys.sp_getapplock @Resource = N'{ProcessingReplyLock}', @LockMode = 'Exclusive', @LockOwner = 'Session';
                    SET @TotalDecisions = @Total;
                    """, StringComparison.Ordinal);
            }
            await db.ExecuteAsync(batch.Replace("Polaris.Polaris.", $"[{db.Database}].Polaris.", StringComparison.OrdinalIgnoreCase));
        }

        if (catalogFaults is null)
        {
            await db.ExecuteAsync("""
                CREATE PROCEDURE BibDedupe.MergeBibs @LeftBibId INT, @RightBibId INT, @UserEmail NVARCHAR(256), @BatchId INT = NULL
                AS SELECT 1;
                """);
        }
        else
        {
            var merge = batches.Single(batch => batch.Contains("CREATE OR ALTER PROCEDURE [BibDedupe].[MergeBibs]"));
            await db.ExecuteAsync(merge
                .Replace("Polaris.Polaris.", $"[{db.Database}].Polaris.", StringComparison.OrdinalIgnoreCase)
                .Replace("[Polaris].sys.sp_executesql", $"[{db.Database}].sys.sp_executesql", StringComparison.OrdinalIgnoreCase));
        }
        await db.ExecuteAsync(useRealNotDuplicate
            ? batches.Single(batch => batch.Contains("CREATE OR ALTER PROCEDURE BibDedupe.MarkNotDuplicate"))
            : """
            CREATE PROCEDURE BibDedupe.MarkNotDuplicate @LeftBibId INT, @RightBibId INT, @UserEmail NVARCHAR(256)
            AS THROW 51090, 'Synthetic decision failure.', 1;
            """);

        if (includeReviewPairs)
        {
            foreach (var declaration in new[]
            {
                "CREATE TABLE BibDedupe.Pairs", "CREATE TABLE BibDedupe.PairMatches", "CREATE TABLE BibDedupe.PairAssignments",
                "CREATE OR ALTER FUNCTION BibDedupe.GetPairs", "CREATE OR ALTER FUNCTION BibDedupe.GetDecisionQueue"
            })
            {
                var batch = batches.Single(batch => batch.Contains(declaration, StringComparison.Ordinal));
                await db.ExecuteAsync(batch.Replace("Polaris.Polaris.", $"[{db.Database}].Polaris.", StringComparison.OrdinalIgnoreCase));
            }
            await db.ExecuteAsync("INSERT INTO BibDedupe.Pairs (PrimaryMARCTOMID, LeftBibId, RightBibId) VALUES (1, 10, 20);");
        }
    }

    private static async Task CreateSyntheticCatalogAsync(SqlConnection db, string catalogFaults)
    {
        const string catalog = """
            CREATE SCHEMA Polaris;
            GO
            CREATE TABLE Polaris.CatalogEffects (Id INT IDENTITY, Operation NVARCHAR(64));
            CREATE TABLE Polaris.Faults (Operation NVARCHAR(64));
            INSERT INTO Polaris.Faults SELECT value FROM STRING_SPLIT(@CatalogFaults, ',');
            CREATE TABLE Polaris.PolarisUsers (PolarisUserID INT, ExternalID NVARCHAR(256), OrganizationID INT);
            CREATE TABLE Polaris.Organizations (OrganizationID INT, OrganizationCodeID INT, ParentOrganizationID INT);
            INSERT INTO Polaris.Organizations VALUES (1, 3, 2), (2, 2, NULL);
            CREATE TABLE Polaris.BibliographicRecords
                (BibliographicRecordID INT PRIMARY KEY, BrowseTitle NVARCHAR(100), BrowseAuthor NVARCHAR(100), RecordStatusID INT);
            INSERT INTO Polaris.BibliographicRecords VALUES
                (10, N'Left', N'Author', 1), (20, N'Right', N'Author', 1),
                (30, N'Other left', N'Author', 1), (40, N'Other right', N'Author', 1),
                (50, N'Bib 50', N'Author', 1), (60, N'Bib 60', N'Author', 1),
                (70, N'Bib 70', N'Author', 1), (80, N'Bib 80', N'Author', 1),
                (90, N'Bib 90', N'Author', 1), (91, N'Bib 91', N'Author', 1);
            CREATE TABLE Polaris.MARCTypeOfMaterial (MARCTypeOfMaterialID INT, Description NVARCHAR(100));
            INSERT INTO Polaris.MARCTypeOfMaterial VALUES (1, N'Book');
            CREATE TABLE Polaris.SysHoldRequests (BibliographicRecordID INT, SysHoldStatusID INT);
            CREATE TABLE Polaris.BibliographicTags (
                BibliographicTagID INT IDENTITY, BibliographicRecordID INT, Sequence INT, TagNumber INT,
                IndicatorOne CHAR(1), IndicatorTwo CHAR(1), EffectiveTagNumber INT);
            CREATE TABLE Polaris.BibliographicSubfields (
                BibliographicTagID INT, Sequence INT, Subfield CHAR(1), Data NVARCHAR(MAX), AuthorizingRecordID INT);
            GO
            CREATE PROCEDURE Polaris.RecordCatalogEffect @Operation NVARCHAR(64) AS
            BEGIN
                INSERT INTO Polaris.CatalogEffects VALUES (@Operation);
                IF EXISTS (SELECT 1 FROM Polaris.Faults WHERE Operation = @Operation)
                BEGIN
                    DECLARE @Error NVARCHAR(2048) = CONCAT(N'Synthetic failure in ', @Operation, N'.',
                        CASE WHEN EXISTS (SELECT 1 FROM Polaris.Faults WHERE Operation <> @Operation)
                             THEN CONCAT(N' ', REPLICATE(N'x', 1500)) END);
                    THROW 51100, @Error, 1;
                END
            END;
            GO
            CREATE PROCEDURE Polaris.Cat_RetainBibRecordDataByID
                @Bib INT, @Unused INT, @Branch INT, @User INT, @Station INT AS
                SELECT CAST(NULL AS INT), CAST(NULL AS INT), CAST(NULL AS CHAR(1)), CAST(NULL AS CHAR(1)),
                       CAST(NULL AS CHAR(1)), CAST(NULL AS NVARCHAR(MAX)), CAST(NULL AS INT) WHERE 1 = 0;
            GO
            CREATE PROCEDURE Polaris.UnIndexBib @Bib INT AS EXEC Polaris.RecordCatalogEffect 'UnIndexBib';
            GO
            CREATE PROCEDURE Polaris.IndexBib @Bib INT AS EXEC Polaris.RecordCatalogEffect 'IndexBib';
            GO
            CREATE PROCEDURE Polaris.Cat_ReassignBibRecordLinks
                @Keep INT, @Delete INT, @Branch INT, @User INT, @Station INT AS
                EXEC Polaris.RecordCatalogEffect 'Cat_ReassignBibRecordLinks';
            GO
            CREATE PROCEDURE Polaris.Cat_DeleteBibRecordProcessing
                @Delete INT, @Branch INT, @User INT, @Station INT, @Keep INT, @Unused INT,
                @Deleted BIT OUTPUT, @Marked BIT OUTPUT, @Widows NVARCHAR(MAX) OUTPUT AS
            BEGIN
                DELETE FROM Polaris.BibliographicRecords WHERE BibliographicRecordID = @Delete;
                SET @Deleted = 1;
                SET @Marked = 0;
                SET @Widows = NULL;
            END;
            """;
        foreach (var batch in Regex.Split(catalog, @"(?im)^\s*GO\s*$"))
        {
            await db.ExecuteAsync(batch, new { CatalogFaults = catalogFaults });
        }
    }

    private static PairDecision CreateDecision(int leftBibId, int rightBibId, BibDupePairAction action) => new()
    {
        Pair = new BibDupePair { LeftBibId = leftBibId, RightBibId = rightBibId },
        Action = action
    };

    private static Task AddDecisionsAsync(SqlConnection db) => db.ExecuteAsync("""
        INSERT INTO BibDedupe.DecisionQueue(UserEmail, LeftBibId, RightBibId, ActionId)
        VALUES (@Reviewer, 10, 20, 1), (@Reviewer, 30, 40, 2), (@OtherReviewer, 50, 60, 3);
        """, new { Reviewer, OtherReviewer });

    private sealed class AcknowledgingClient(IBackgroundJobClient client, bool loseAcknowledgement) : IBackgroundJobClient
    {
        public string? AcceptedJobId { get; private set; }

        public string Create(Job job, IState state)
        {
            AcceptedJobId = client.Create(job, state);
            return loseAcknowledgement
                ? throw new InvalidOperationException("Hangfire accepted the job but its acknowledgement was lost.")
                : AcceptedJobId;
        }

        public bool ChangeState(string jobId, IState state, string expectedState) =>
            client.ChangeState(jobId, state, expectedState);
    }

    private sealed class WorkerActivator(DecisionProcessingJob worker) : JobActivator
    {
        public override object ActivateJob(Type jobType) => worker;
    }

    private static BackgroundJobServer StartWorker(SqlServerStorage storage, DecisionProcessingJob worker, PerformedJobs observer) =>
        new(new BackgroundJobServerOptions
        {
            Activator = new WorkerActivator(worker),
            FilterProvider = new JobFilterProviderCollection { new JobFilterCollection { observer }, new JobFilterAttributeFilterProvider() },
            WorkerCount = 1,
            IsLightweightServer = true
        }, storage);

    private static SqlServerStorage CreateCrashTestStorage(string connectionString) => new(connectionString, new SqlServerStorageOptions
    {
        PrepareSchemaIfNecessary = true,
        TryAutoDetectSchemaDependentOptions = false,
        SlidingInvisibilityTimeout = TimeSpan.FromSeconds(6),
        QueuePollInterval = TimeSpan.Zero
    });

    private static async Task StopWorkerAfterProcessingAsync(string connectionString, SqlDecisionBatchTracker tracker, int batchId)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var testType = typeof(DecisionProcessingSqlIntegrationTests);
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(testType.Assembly.Location);
        start.ArgumentList.Add($"--TestCaseFilter:FullyQualifiedName={testType.FullName}.{nameof(Hangfire_Redelivery_After_Worker_Crash_Requires_Reconciliation)}");
        start.Environment[CrashWorkerConnectionVariable] = connectionString;

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            while ((await tracker.GetByBatchIdAsync(batchId))!.ProcessingFinishedAt is null)
            {
                if (process.HasExited)
                {
                    Assert.Fail($"The isolated worker exited before SQL finished. {await output} {await errors}");
                }

                await Task.Delay(50, timeout.Token);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }


    private static async Task<string> ReadFinalHangfireStateAsync(SqlServerStorage storage, string jobId)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        using var connection = storage.GetConnection();
        while (true)
        {
            var state = connection.GetJobData(jobId).State;
            if (state == SucceededState.StateName || state == FailedState.StateName)
            {
                return state;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<DateTime> WaitForBatchLockAsync(SqlConnection observer, DateTime? previousWait = null)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        var command = new CommandDefinition("""
            SELECT MAX(start_time) FROM sys.dm_exec_requests
            WHERE database_id = DB_ID() AND blocking_session_id > 0
                AND wait_resource LIKE 'APPLICATION:%bib-dedupe:batch:%';
            """, cancellationToken: timeout.Token);
        while (true)
        {
            if (await observer.ExecuteScalarAsync<DateTime?>(command) is { } start && start > previousWait.GetValueOrDefault())
            {
                return start;
            }
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class PerformedJobs : IServerFilter
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Exception?>> _completion = new();

        public Task<Exception?> WaitAsync(string jobId) => Completion(jobId).Task.WaitAsync(TestTimeout);

        public void OnPerforming(PerformingContext context) { }

        public void OnPerformed(PerformedContext context) =>
            Completion(context.BackgroundJob.Id).TrySetResult(context.Exception);

        private TaskCompletionSource<Exception?> Completion(string jobId) =>
            _completion.GetOrAdd(jobId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
