using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public class SqlDecisionStore(IDbConnection db) : IDecisionStore
{
    public Task AddAsync(string userId, PairDecision decision) => MutateAsync(userId, async transaction =>
    {
        var keepLeftId = (int)BibDupePairAction.KeepLeft;
        var keepRightId = (int)BibDupePairAction.KeepRight;

        var existingMergesQuery = @"
            SELECT LeftBibId, RightBibId, ActionId
            FROM BibDedupe.DecisionQueue
            WHERE UserEmail = @UserEmail
              AND ActionId IN (@KeepLeftId, @KeepRightId)
              AND NOT (LeftBibId = @LeftBibId AND RightBibId = @RightBibId)";

        var parameters = new
        {
            UserEmail = userId,
            LeftBibId = decision.Pair.LeftBibId,
            RightBibId = decision.Pair.RightBibId,
            ActionId = (int)decision.Action,
            KeepLeftId = keepLeftId,
            KeepRightId = keepRightId
        };

        var mergeRows = await db.QueryAsync<DecisionSummaryRow>(existingMergesQuery, parameters, transaction);

        var decisions = mergeRows.Select(r => new PairDecision
        {
            Pair = new BibDupePair
            {
                LeftBibId = r.LeftBibId,
                RightBibId = r.RightBibId
            },
            Action = (BibDupePairAction)r.ActionId
        }).ToList();

        decisions.Add(decision);

        DecisionConflictValidator.EnsureNoMergeConflicts(decisions);

        var updated = await db.ExecuteAsync($"""
            {SqlDecisionBatchTracker.SetOptions}
            UPDATE BibDedupe.DecisionQueue SET ActionId = @ActionId
            WHERE UserEmail = @UserEmail AND LeftBibId = @LeftBibId AND RightBibId = @RightBibId;
            """, parameters, transaction);

        if (updated == 0)
        {
            await db.ExecuteAsync($"""
                {SqlDecisionBatchTracker.SetOptions}
                INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
                VALUES (@UserEmail, @LeftBibId, @RightBibId, @ActionId);
                """, parameters, transaction);
        }
    });

    public async Task<IEnumerable<PairDecision>> GetAllAsync(string userId)
    {
        const string query = @"SELECT LeftBibId, RightBibId, ActionId, PrimaryMarcTomId,
                                         LeftTitle, LeftAuthor, RightTitle, RightAuthor,
                                         TOM, MatchesJson
                                  FROM BibDedupe.GetDecisionQueue(@UserEmail)";

        var rows = (await db.QueryAsync<DecisionRow>(
            query,
            new
            {
                UserEmail = userId
            })).ToList();

        var decisions = new List<PairDecision>(rows.Count);

        foreach (var row in rows)
        {
            if (row.PrimaryMarcTomId.HasValue)
            {
                decisions.Add(MapRow(row));
            }
            else
            {
                decisions.Add(new PairDecision
                {
                    Pair = new BibDupePair
                    {
                        LeftBibId = row.LeftBibId,
                        RightBibId = row.RightBibId
                    },
                    Action = (BibDupePairAction)row.ActionId
                });
            }
        }

        return decisions;
    }

    public async Task<PairDecision?> GetAsync(string userId, int leftBibId, int rightBibId)
    {
        const string query = @"SELECT LeftBibId, RightBibId, ActionId, PrimaryMarcTomId,
                                         LeftTitle, LeftAuthor, RightTitle, RightAuthor,
                                         TOM, MatchesJson
                                  FROM BibDedupe.GetDecisionQueue(@UserEmail)
                                  WHERE LeftBibId = @LeftBibId AND RightBibId = @RightBibId";

        var row = await db.QueryFirstOrDefaultAsync<DecisionRow>(
            query,
            new
            {
                UserEmail = userId,
                LeftBibId = leftBibId,
                RightBibId = rightBibId
            });

        if (row is null)
        {
            return null;
        }

        return row.PrimaryMarcTomId.HasValue
            ? MapRow(row)
            : new PairDecision
            {
                Pair = new BibDupePair
                {
                    LeftBibId = row.LeftBibId,
                    RightBibId = row.RightBibId
                },
                Action = (BibDupePairAction)row.ActionId
            };
    }

    public Task RemoveAsync(string userId, int leftBibId, int rightBibId) => MutateAsync(userId, transaction =>
        db.ExecuteAsync($"""
            {SqlDecisionBatchTracker.SetOptions}
            DELETE FROM BibDedupe.DecisionQueue
            WHERE UserEmail = @UserEmail AND LeftBibId = @LeftBibId AND RightBibId = @RightBibId;
            """, new { UserEmail = userId, LeftBibId = leftBibId, RightBibId = rightBibId }, transaction));

    public Task UpdateAsync(string userId, PairDecision decision) => AddAsync(userId, decision);

    public async Task<int> CountAsync(string userId) =>
        await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionQueue WHERE UserEmail = @UserEmail", new { UserEmail = userId });

    private async Task MutateAsync(string userId, Func<IDbTransaction, Task> mutate)
    {
        var connection = (DbConnection)db;
        var openedHere = connection.State == ConnectionState.Closed;
        if (openedHere)
        {
            await connection.OpenAsync();
        }

        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await SqlDecisionQueueLock.AcquireAsync(connection, transaction, userId);
            await SqlDecisionQueueLock.ThrowIfActiveAsync(connection, transaction, userId);

            await mutate(transaction);
            await transaction.CommitAsync();
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static PairDecision MapRow(DecisionRow row) => new()
    {
        Pair = new BibDupePair
        {
            LeftBibId = row.LeftBibId,
            RightBibId = row.RightBibId,
            LeftTitle = row.LeftTitle,
            LeftAuthor = row.LeftAuthor,
            RightTitle = row.RightTitle,
            RightAuthor = row.RightAuthor,
            TOM = row.TOM,
            PrimaryMarcTomId = row.PrimaryMarcTomId!.Value,
            Matches = PairMatch.FromJson(row.MatchesJson)
        },
        Action = (BibDupePairAction)row.ActionId
    };

    private sealed class DecisionRow
    {
        public int LeftBibId { get; init; }
        public int RightBibId { get; init; }
        public int ActionId { get; init; }
        public int? PrimaryMarcTomId { get; init; }
        public string? LeftTitle { get; init; }
        public string? LeftAuthor { get; init; }
        public string? RightTitle { get; init; }
        public string? RightAuthor { get; init; }
        public string? TOM { get; init; }
        public string? MatchesJson { get; init; }
    }

    private sealed class DecisionSummaryRow
    {
        public int LeftBibId { get; init; }
        public int RightBibId { get; init; }
        public int ActionId { get; init; }
    }
}
