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
    public async Task AddAsync_Rejects_A_Conflicting_Merge_Without_Writing(BibDupePairAction existingAction, int mergedBibId)
    {
        await _store.AddAsync(UserEmail, CreateDecision(10, 20, existingAction));

        var failure = await FluentActions.Awaiting(() =>
            _store.AddAsync(UserEmail, CreateDecision(30, mergedBibId, BibDupePairAction.KeepLeft)))
            .Should().ThrowAsync<DecisionConflictException>();

        failure.Which.ConflictingBibId.Should().Be(mergedBibId);
        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)existingAction));
    }

    [TestMethod]
    public async Task AddAsync_Stores_A_Merge_Alongside_Non_Merges_And_Another_Reviewers_Merge()
    {
        await _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.Skip));
        await _store.AddAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.NotDuplicate));
        await _store.AddAsync(OtherEmail, CreateDecision(40, 20, BibDupePairAction.KeepLeft));

        await _store.AddAsync(UserEmail, CreateDecision(50, 20, BibDupePairAction.KeepLeft));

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
    public async Task AddAsync_Blocks_Inserts_For_Global_History_And_Preserves_Queued_Updates(
        BibDupePairAction action, int keptBibId, int deletedBibId, bool noCount)
    {
        await _connection.ExecuteAsync(noCount ? "SET NOCOUNT ON;" : "SET NOCOUNT OFF;");
        await _store.AddAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.Skip));
        await _connection.ExecuteAsync("""
            INSERT INTO BibDedupe.PairDecisions (UserEmail, KeptBibId, DeletedBibId, ActionId)
            VALUES (@OtherEmail, @KeptBibId, @DeletedBibId, @ActionId);
            """, new { OtherEmail, KeptBibId = keptBibId, DeletedBibId = deletedBibId, ActionId = (int)action });

        var conflict = await Assert.ThrowsExceptionAsync<DecisionConflictException>(() =>
            _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight)));
        conflict.Message.Should().Contain("already been processed");
        (await _store.CountAsync(UserEmail)).Should().Be(0);

        (await _store.UpdateAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.NotDuplicate))).Should().BeTrue();
        await _store.AddAsync(UserEmail, CreateDecision(30, 40, BibDupePairAction.Skip));
        (await _store.CountAsync(UserEmail)).Should().Be(1);
    }

    [TestMethod]
    public async Task UpdateAsync_Changes_The_Existing_Pair_Without_Conflicting_With_Itself()
    {
        (await _store.UpdateAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight))).Should().BeFalse();
        (await ReadQueueAsync()).Should().BeEmpty();

        await _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));

        (await _store.UpdateAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight))).Should().BeTrue();

        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepRight));

        await _store.AddAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.Skip));
        await FluentActions.Awaiting(() => _store.UpdateAsync(UserEmail, CreateDecision(30, 20, BibDupePairAction.KeepLeft)))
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
        await _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));
        var tracker = new SqlDecisionBatchTracker(_connection);
        var batch = await tracker.StartAsync(UserEmail, DateTimeOffset.Now);
        Assert.IsNotNull(batch);

        await FluentActions.Awaiting(() => _store.AddAsync(UserEmail, CreateDecision(30, 40, BibDupePairAction.Skip)))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, UserEmail, DateTimeOffset.Now)).Should().BeTrue();
        await FluentActions.Awaiting(() => _store.UpdateAsync(UserEmail.ToUpperInvariant(), CreateDecision(10, 20, BibDupePairAction.KeepRight)))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();
        await FluentActions.Awaiting(() => _store.RemoveAsync(UserEmail, 10, 20))
            .Should().ThrowAsync<ActiveDecisionBatchExistsException>();

        await _store.AddAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.Skip));
        await _store.UpdateAsync(OtherEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight));
        await _store.RemoveAsync(OtherEmail, 10, 20);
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

        await using var gate = await _connection.BeginTransactionAsync();
        (await _connection.QuerySingleAsync<int>("""
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = 'test-queue-write', @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @Result;
            """, transaction: gate)).Should().Be(0);

        var edit = new SqlDecisionStore(editor).AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));
        Task<DecisionBatchStatus?>? reservation = null;
        try
        {
            await WaitForBlockAsync(observer, editorSession, gateSession);
            reservation = new SqlDecisionBatchTracker(submitter).StartAsync(UserEmail.ToUpperInvariant(), DateTimeOffset.Now);
            await WaitForBlockAsync(observer, submitterSession, editorSession);

            await new SqlDecisionStore(observer).AddAsync(OtherEmail, CreateDecision(30, 40, BibDupePairAction.Skip))
                .WaitAsync(TimeSpan.FromSeconds(5));
            (await new SqlDecisionBatchTracker(observer).StartAsync(OtherEmail, DateTimeOffset.Now)
                .WaitAsync(TimeSpan.FromSeconds(5))).Should().NotBeNull();
        }
        finally
        {
            await gate.RollbackAsync();
            await Task.WhenAll(edit, (Task?)reservation ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        }

        (await reservation!).Should().NotBeNull();
        (await ReadQueueAsync()).Should().BeEquivalentTo(new[]
        {
            new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepLeft),
            new QueueEntry(OtherEmail, 30, 40, (int)BibDupePairAction.Skip)
        });
    }

    [TestMethod]
    public async Task An_Edit_Waiting_Behind_Reservation_Sees_The_Active_Batch()
    {
        await _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));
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

        // Pause reservation inside its queue check, after it has acquired the reviewer lock.
        await using var gate = await _connection.BeginTransactionAsync();
        await _connection.ExecuteAsync("""
            UPDATE BibDedupe.DecisionQueue WITH (ROWLOCK) SET ActionId = ActionId
            WHERE UserEmail = @UserEmail AND LeftBibId = 10 AND RightBibId = 20;
            """, new { UserEmail }, gate);
        var reservation = new SqlDecisionBatchTracker(submitter).StartAsync(UserEmail, DateTimeOffset.Now);
        Task? edit = null;
        try
        {
            await WaitForBlockAsync(observer, submitterSession, gateSession, "KEY");
            edit = new SqlDecisionStore(editor).RemoveAsync(UserEmail, 10, 20);
            await WaitForBlockAsync(observer, editorSession, submitterSession);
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

    private static async Task WaitForBlockAsync(SqlConnection observer, int blocked, int blocker, string resourceType = "APPLICATION")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var command = new CommandDefinition("""
                SELECT COUNT(*) FROM sys.dm_exec_requests AS r
                JOIN sys.dm_tran_locks AS l ON l.request_session_id = r.session_id
                WHERE r.session_id = @Blocked AND r.blocking_session_id = @Blocker
                  AND l.resource_type = @ResourceType AND l.request_status = 'WAIT';
                """, new { Blocked = blocked, Blocker = blocker, ResourceType = resourceType }, cancellationToken: timeout.Token);
            if (await observer.QuerySingleAsync<int>(command) == 1)
            {
                return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private Task<IEnumerable<QueueEntry>> ReadQueueAsync() => _connection.QueryAsync<QueueEntry>(
        "SELECT UserEmail, LeftBibId, RightBibId, ActionId FROM BibDedupe.DecisionQueue");

    private static PairDecision CreateDecision(int left, int right, BibDupePairAction action) => new()
    {
        Pair = new BibDupePair { LeftBibId = left, RightBibId = right },
        Action = action
    };

    private sealed record QueueEntry(string UserEmail, int LeftBibId, int RightBibId, int ActionId);
}
