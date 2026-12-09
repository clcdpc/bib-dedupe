using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class SqlDecisionStoreTests
{
    private const string UserEmail = "reviewer@example.test";
    private const string OtherEmail = "other@example.test";
    private string? _adminConnectionString;
    private string? _databaseName;
    private SqlConnection _connection = null!;
    private SqlDecisionStore _store = null!;

    [TestInitialize]
    public async Task CreateQueueDatabaseAsync()
    {
        var portValue = Environment.GetEnvironmentVariable("BIB_DEDUPE_TEST_SQL_PORT");
        var password = Environment.GetEnvironmentVariable("BIB_DEDUPE_TEST_SQL_PASSWORD");
        if (string.IsNullOrEmpty(portValue) && string.IsNullOrEmpty(password))
        {
            Assert.Inconclusive("Set up the disposable SQL Server described in tests/README.md to run this test.");
        }

        if (!int.TryParse(portValue, out var port) || port is < 1 or > 65535 || string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Set both the disposable SQL Server port and password.");
        }

        var connectionString = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{port}",
            InitialCatalog = "master",
            UserID = "sa",
            Password = password,
            TrustServerCertificate = true,
            Pooling = false
        };
        _adminConnectionString = connectionString.ConnectionString;
        var databaseName = $"BibDedupeTests_{Guid.NewGuid():N}";
        await using (var admin = new SqlConnection(_adminConnectionString))
        {
            await admin.ExecuteAsync($"CREATE DATABASE [{databaseName}]");
        }

        _databaseName = databaseName;
        connectionString.InitialCatalog = databaseName;
        _connection = new SqlConnection(connectionString.ConnectionString);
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

        if (_databaseName is not null)
        {
            await using var admin = new SqlConnection(_adminConnectionString);
            await admin.ExecuteAsync($"DROP DATABASE [{_databaseName}]");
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

    [TestMethod]
    public async Task UpdateAsync_Changes_The_Existing_Pair_Without_Conflicting_With_Itself()
    {
        await _store.AddAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepLeft));

        await _store.UpdateAsync(UserEmail, CreateDecision(10, 20, BibDupePairAction.KeepRight));

        (await ReadQueueAsync()).Should().Equal(new QueueEntry(UserEmail, 10, 20, (int)BibDupePairAction.KeepRight));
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
