using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class SqlDecisionStoreTests
{
    private const string UserEmail = "reviewer@example.test";
    private const string OtherEmail = "other@example.test";
    private SqlTestDatabase? _database;
    private SqlConnection _connection = null!;
    private SqlDecisionStore _store = null!;

    [TestInitialize]
    public async Task CreateQueueDatabaseAsync()
    {
        _database = await SqlTestDatabase.CreateAsync();
        _connection = _database.CreateConnection();
        await _connection.OpenAsync();
        await _connection.ExecuteAsync("CREATE SCHEMA BibDedupe");
        await _connection.ExecuteAsync("""
            CREATE TABLE BibDedupe.DecisionQueue (
                UserEmail NVARCHAR(256) NOT NULL,
                LeftBibId INT NOT NULL,
                RightBibId INT NOT NULL,
                ActionId INT NOT NULL,
                QueueVersion ROWVERSION NOT NULL,
                PRIMARY KEY (UserEmail, LeftBibId, RightBibId)
            );

            CREATE TABLE BibDedupe.PairDecisions (
                UserEmail NVARCHAR(256) NOT NULL,
                KeptBibId INT NOT NULL,
                DeletedBibId INT NULL,
                ActionId INT NOT NULL
            );

            CREATE TABLE BibDedupe.DecisionBatches (
                BatchId INT IDENTITY PRIMARY KEY,
                UserEmail NVARCHAR(256) NOT NULL,
                JobId NVARCHAR(128) NOT NULL,
                StartedAt DATETIME2 NOT NULL,
                CompletedAt DATETIME2 NULL,
                FailedAt DATETIME2 NULL,
                FailureMessage NVARCHAR(1024) NULL,
                DispatchStartedAt DATETIME2 NULL,
                ExecutionStartedAt DATETIME2 NULL,
                ExecutionClaimAttemptId UNIQUEIDENTIFIER NULL,
                ProcessingStartedAt DATETIME2 NULL,
                ProcessingFinishedAt DATETIME2 NULL,
                ProcessingSucceeded BIT NULL
            );
            """);
        _store = new SqlDecisionStore(_connection);
    }

    [TestCleanup]
    public async Task DropQueueDatabaseAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [DataTestMethod]
    [DataRow(BibDupePairAction.KeepLeft, 20)]
    [DataRow(BibDupePairAction.KeepRight, 10)]
    public async Task TryAddAsync_Rejects_A_Conflicting_Merge_Without_Writing(BibDupePairAction existingAction, int mergedBibId)
    {
        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, existingAction))).Should().BeTrue();

        var failure = await FluentActions.Awaiting(() =>
            _store.TryAddAsync(UserEmail, CreateDecision(30, mergedBibId, BibDupePairAction.KeepLeft)))
            .Should().ThrowAsync<DecisionConflictException>();

        failure.Which.ConflictingBibId.Should().Be(mergedBibId);
        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)existingAction));
    }

    [TestMethod]
    public async Task TryAddAsync_Stores_A_Merge_Alongside_Non_Merges_And_Another_Reviewers_Merge()
    {
        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        (await _store.TryAddAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.NotDuplicate))).Should().BeTrue();
        (await _store.TryAddAsync(OtherEmail, CreateDecision(40, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();

        (await _store.TryAddAsync(UserEmail, CreateDecision(50, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();

        (await ReadQueueAsync()).Should().BeEquivalentTo(new[]
        {
            new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.Skip),
            new QueueEntry(UserEmail, 30, 20, (int)BibDupePairAction.NotDuplicate),
            new QueueEntry(OtherEmail, 40, 20, (int)BibDupePairAction.KeepLeft),
            new QueueEntry(UserEmail, 50, 20, (int)BibDupePairAction.KeepLeft)
        });
    }

    [DataTestMethod]
    [DataRow(BibDupePairAction.KeepLeft, 10, 20, true)]
    [DataRow(BibDupePairAction.KeepRight, 20, 10, false)]
    [DataRow(BibDupePairAction.NotDuplicate, 10, 20, false)]
    [DataRow(BibDupePairAction.Skip, 10, 20, true)]
    public async Task TryAddAsync_Blocks_Inserts_For_Global_History_And_Preserves_Queued_Updates(
        BibDupePairAction action, int keptBibId, int deletedBibId, bool noCount)
    {
        await _connection.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        (await _store.TryAddAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        await _connection.ExecuteAsync("""
            INSERT INTO BibDedupe.PairDecisions (UserEmail, KeptBibId, DeletedBibId, ActionId)
            VALUES (@OtherEmail, @KeptBibId, @DeletedBibId, @ActionId);
            """, new { OtherEmail, KeptBibId = keptBibId, DeletedBibId = deletedBibId, ActionId = (int)action });

        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight))).Should().BeFalse();
        (await _store.CountAsync(UserEmail)).Should().Be(0);

        (await _store.UpdateAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.NotDuplicate),
            await ReadVersionAsync(OtherEmail, 10, 20))).Should().BeTrue();
        (await _store.TryAddAsync(UserEmail, CreateDecision(30, 40, BibDupePairAction.Skip))).Should().BeTrue();
        (await _store.CountAsync(UserEmail)).Should().Be(1);
    }

    [TestMethod]
    public async Task UpdateAsync_Changes_The_Existing_Pair_Without_Conflicting_With_Itself()
    {
        (await _store.UpdateAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight), new byte[8])).Should().BeFalse();
        (await ReadQueueAsync()).Should().BeEmpty();

        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();

        (await _store.UpdateAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight),
            await ReadVersionAsync(UserEmail, 10, 20))).Should().BeTrue();

        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepRight));

        (await _store.TryAddAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.Skip))).Should().BeTrue();
        var version = await ReadVersionAsync(UserEmail, 30, 20);
        await FluentActions.Awaiting(() => _store.UpdateAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.KeepLeft), version))
            .Should().ThrowAsync<DecisionConflictException>();
        (await ReadQueueAsync()).Should().BeEquivalentTo(new[]
        {
            new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepRight),
            new QueueEntry(UserEmail, 30, 20, (int)BibDupePairAction.Skip)
        });
    }

    [TestMethod]
    public async Task Only_The_Reserved_Queue_Is_Frozen_For_Editing()
    {
        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();
        var tracker = new SqlDecisionBatchTracker(_connection);
        var batch = await tracker.StartAsync(UserEmail, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(_connection, UserEmail));
        Assert.IsNotNull(batch);

        await FluentActions.Awaiting(() => _store.TryAddAsync(UserEmail, CreateDecision(30, 40, BibDupePairAction.Skip)))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, UserEmail, Guid.NewGuid(), DateTimeOffset.Now)).Should().BeTrue();
        var reviewerVersion = await ReadVersionAsync(UserEmail, 10, 20);
        await FluentActions.Awaiting(() => _store.UpdateAsync(UserEmail.ToUpperInvariant(),
                CreateDecision(10, 20, BibDupePairAction.KeepRight), reviewerVersion))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();
        await FluentActions.Awaiting(() => _store.RemoveAsync(UserEmail, 10, 20, reviewerVersion))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();

        (await _store.TryAddAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.Skip))).Should().BeTrue();
        (await _store.UpdateAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight),
            await ReadVersionAsync(OtherEmail, 10, 20))).Should().BeTrue();
        (await _store.RemoveAsync(OtherEmail, 10, 20, await ReadVersionAsync(OtherEmail, 10, 20))).Should().BeTrue();
        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepLeft));
    }

    [TestMethod]
    public async Task Reservation_Waits_For_An_Existing_Edit_While_Another_Reviewer_Proceeds()
    {
        // Pause an actual store write before commit without changing any production SQL.
        await _connection.ExecuteAsync("""
            CREATE TRIGGER BibDedupe.PauseDecisionInsert ON BibDedupe.DecisionQueue AFTER INSERT AS
            IF EXISTS (SELECT 1 FROM inserted WHERE UserEmail = 'reviewer@example.test')
            BEGIN
                DECLARE @Result int;
                EXEC @Result = sys.sp_getapplock @Resource = 'test-queue-write', @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 20000;
                IF @Result < 0 THROW 51001, 'The test gate could not be opened.', 1;
            END;
            """);
        var database = _database!;
        await using var editor = database.CreateConnection();
        await using var submitter = database.CreateConnection();
        await using var observer = database.CreateConnection();
        await editor.OpenAsync();
        await submitter.OpenAsync();
        await observer.OpenAsync();
        int gateSession = await _connection.QuerySingleAsync<int>("SELECT @@SPID");
        int editorSession = await editor.QuerySingleAsync<int>("SELECT @@SPID");
        int submitterSession = await submitter.QuerySingleAsync<int>("SELECT @@SPID");
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(observer, UserEmail);

        await using var gate = await _connection.BeginTransactionAsync();
        (await _connection.QuerySingleAsync<int>("""
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = 'test-queue-write', @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @Result;
            """, transaction: gate)).Should().Be(0);

        var edit = new SqlDecisionStore(editor).TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));
        Task<DecisionBatchStatus?>? reservation = null;
        try
        {
            await SqlTestDatabase.WaitForBlockAsync(observer, editorSession, gateSession);
            reservation = new SqlDecisionBatchTracker(submitter).StartAsync(UserEmail.ToUpperInvariant(), DateTimeOffset.Now, snapshot);
            await SqlTestDatabase.WaitForBlockAsync(observer, submitterSession, editorSession);

            (await new SqlDecisionStore(observer).TryAddAsync(OtherEmail, CreateDecision(30, 40, BibDupePairAction.Skip))
                .WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();
            var otherSnapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(observer, OtherEmail);
            (await new SqlDecisionBatchTracker(observer).StartAsync(OtherEmail, DateTimeOffset.Now, otherSnapshot)
                .WaitAsync(TimeSpan.FromSeconds(5))).Should().NotBeNull();
        }
        finally
        {
            await gate.RollbackAsync();
            (await edit.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
            if (reservation is not null)
            {
                await FluentActions.Awaiting(() => reservation.WaitAsync(TimeSpan.FromSeconds(10)))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("The decision queue changed.");
            }
        }

        (await new SqlDecisionBatchTracker(observer).GetCurrentAsync(UserEmail)).Should().BeNull();
        (await ReadQueueAsync()).Should().BeEquivalentTo(new[]
        {
            new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepLeft),
            new QueueEntry(OtherEmail, 30, 40, (int)BibDupePairAction.Skip)
        });
    }

    [TestMethod]
    public async Task An_Edit_Waiting_Behind_Reservation_Sees_The_Active_Batch()
    {
        (await _store.TryAddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft))).Should().BeTrue();
        var database = _database!;
        await using var editor = database.CreateConnection();
        await using var submitter = database.CreateConnection();
        await using var observer = database.CreateConnection();
        await editor.OpenAsync();
        await submitter.OpenAsync();
        await observer.OpenAsync();
        int gateSession = await _connection.QuerySingleAsync<int>("SELECT @@SPID");
        int editorSession = await editor.QuerySingleAsync<int>("SELECT @@SPID");
        int submitterSession = await submitter.QuerySingleAsync<int>("SELECT @@SPID");
        var snapshot = await SqlTestDatabase.ReadQueueSnapshotAsync(observer, UserEmail);
        var version = await ReadVersionAsync(UserEmail, 10, 20);

        // Pause reservation inside its queue check, after it has acquired the reviewer lock.
        await using var gate = await _connection.BeginTransactionAsync();
        await _connection.ExecuteAsync("""
            UPDATE BibDedupe.DecisionQueue WITH (ROWLOCK) SET ActionId = ActionId
            WHERE UserEmail = @UserEmail AND LeftBibId = 10 AND RightBibId = 20;
            """, new { UserEmail }, gate);
        var reservation = new SqlDecisionBatchTracker(submitter).StartAsync(UserEmail, DateTimeOffset.Now, snapshot);
        Task? edit = null;
        try
        {
            await SqlTestDatabase.WaitForBlockAsync(observer, submitterSession, gateSession, "KEY");
            edit = new SqlDecisionStore(editor).RemoveAsync(UserEmail, 10, 20, version);
            await SqlTestDatabase.WaitForBlockAsync(observer, editorSession, submitterSession);
        }
        finally
        {
            await gate.RollbackAsync();
            (await reservation.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
            if (edit is not null)
            {
                await FluentActions.Awaiting(() => edit.WaitAsync(TimeSpan.FromSeconds(10)))
                    .Should().ThrowAsync<ActiveDecisionBatchExistsException>();
            }
        }

        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepLeft));
    }

    private Task<IEnumerable<QueueEntry>> ReadQueueAsync() => _connection.QueryAsync<QueueEntry>(
        "SELECT UserEmail, LeftBibId, RightBibId, ActionId FROM BibDedupe.DecisionQueue");

    private async Task<byte[]> ReadVersionAsync(string userEmail, int leftBibId, int rightBibId) =>
        (await _connection.ExecuteScalarAsync<byte[]>("""
            SELECT QueueVersion FROM BibDedupe.DecisionQueue
            WHERE UserEmail = @userEmail AND LeftBibId = @leftBibId AND RightBibId = @rightBibId;
            """, new { userEmail, leftBibId, rightBibId }))!;

    private static PairDecision CreateDecision(int left, int right, BibDupePairAction action) => new()
    {
        Pair = new BibDupePair { LeftBibId = left, RightBibId = right },
        Action = action
    };

    private sealed record QueueEntry(string UserEmail, int LeftBibId, int RightBibId, int ActionId);
}
