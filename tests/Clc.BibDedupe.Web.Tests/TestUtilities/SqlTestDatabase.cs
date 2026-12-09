using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Tests.TestUtilities;

internal sealed class SqlTestDatabase(string databaseName, string adminConnectionString, string connectionString) : IAsyncDisposable
{
    public string DatabaseName { get; } = databaseName;
    public string AdminConnectionString { get; } = adminConnectionString;
    public string ConnectionString { get; } = connectionString;

    public SqlConnection CreateConnection() => new(ConnectionString);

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
