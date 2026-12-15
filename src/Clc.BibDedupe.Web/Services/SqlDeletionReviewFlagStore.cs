using System.Data;
using Clc.BibDedupe.Web.Models;
using Dapper;

namespace Clc.BibDedupe.Web.Services;

public sealed class SqlDeletionReviewFlagStore(IDbConnection db) : IDeletionReviewFlagStore
{
    public async Task<IReadOnlyList<DeletionReviewFlag>> GetAllAsync(string email) =>
        (await db.QueryAsync<DeletionReviewFlag>("""
            SELECT BibId, CreatedAt, Title, FlagVersion AS Version
            FROM BibDedupe.DeletionReviewFlags WHERE UserEmail = @email
            ORDER BY CreatedAt DESC, BibId
            """, new { email })).AsList();

    public async Task<IReadOnlySet<int>> GetFlaggedIdsAsync(string email, int left, int right) =>
        (await db.QueryAsync<int>("""
            SELECT BibId FROM BibDedupe.DeletionReviewFlags
            WHERE UserEmail = @email AND BibId IN (@left, @right)
            """, new { email, left, right })).ToHashSet();

    public Task SaveAsync(string email, int bibId, string? title) =>
        db.ExecuteAsync("""
            INSERT INTO BibDedupe.DeletionReviewFlags (UserEmail, BibId, Title)
            SELECT @email, @bibId, CONVERT(nvarchar(512), @title)
            WHERE NOT EXISTS (
                SELECT 1 FROM BibDedupe.DeletionReviewFlags WITH (UPDLOCK, HOLDLOCK)
                WHERE UserEmail = @email AND BibId = @bibId
            );
            """, new { email, bibId, title });

    public async Task<bool> RemoveAsync(string email, int bibId, byte[] version) =>
        await db.QuerySingleAsync<int>("""
            DELETE FROM BibDedupe.DeletionReviewFlags
            WHERE UserEmail = @email AND BibId = @bibId AND FlagVersion = @version;
            SELECT @@ROWCOUNT;
            """, new { email, bibId, version }) == 1;
}
