using System.Data;
using Clc.BibDedupe.Web.Models;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Tests.TestUtilities;

internal sealed class SqlTestDatabase(string databaseName, string adminConnectionString, string connectionString) : IAsyncDisposable
{
    public string DatabaseName { get; } = databaseName;
    public string AdminConnectionString { get; } = adminConnectionString;
    public string ConnectionString { get; } = connectionString;

    public SqlConnection CreateConnection() => new(ConnectionString);

    public static async Task<IReadOnlySet<string>> ReadQueueSnapshotAsync(IDbConnection db, string userEmail) =>
        (await db.QueryAsync<(int Left, int Right, byte[] Version)>(
            "SELECT LeftBibId, RightBibId, QueueVersion FROM BibDedupe.DecisionQueue WHERE UserEmail = @userEmail",
            new { userEmail })).Select(row => DecisionQueueSnapshot.Entry(row.Left, row.Right, row.Version)).ToHashSet();

    public static async Task WaitForBlockAsync(SqlConnection observer, int blocked, int blocker,
        string resourceType = "APPLICATION", TimeSpan? waitTimeout = null)
    {
        using var timeout = new CancellationTokenSource(waitTimeout ?? TimeSpan.FromSeconds(5));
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

    public static async Task<SqlTestDatabase> CreateAsync()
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
        var adminConnectionString = connectionString.ConnectionString;
        var databaseName = $"BibDedupeTests_{Guid.NewGuid():N}";
        await using var admin = new SqlConnection(adminConnectionString);
        await admin.ExecuteAsync($"CREATE DATABASE [{databaseName}]");

        connectionString.InitialCatalog = databaseName;
        return new SqlTestDatabase(databaseName, adminConnectionString, connectionString.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await using var admin = new SqlConnection(AdminConnectionString);
        await admin.ExecuteAsync($"DROP DATABASE [{DatabaseName}]");
    }
}
