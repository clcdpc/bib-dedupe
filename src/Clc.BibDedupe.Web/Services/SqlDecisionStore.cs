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
    public async Task AddAsync(string userId, PairDecision decision)
    {
        if (!await SaveAsync(userId, decision, updateOnly: false))
        {
            throw new DecisionConflictException(decision.Pair.LeftBibId, "This pair has already been processed. Refresh the review page.");
        }
    }

    public Task<bool> UpdateAsync(string userId, PairDecision decision) => SaveAsync(userId, decision, updateOnly: true);

    private Task<bool> SaveAsync(string userId, PairDecision decision, bool updateOnly) => MutateAsync(userId, async transaction =>
    {
        var keepLeftId = (int)BibDupePairAction.KeepLeft;
        var keepRightId = (int)BibDupePairAction.KeepRight;

        var relatedDecisionsQuery = @"
            SELECT LeftBibId, RightBibId, ActionId
            FROM BibDedupe.DecisionQueue
            WHERE UserEmail = @UserEmail
              AND (ActionId IN (@KeepLeftId, @KeepRightId)
                   OR (LeftBibId = @LeftBibId AND RightBibId = @RightBibId))";

        var parameters = new
        {
            UserEmail = userId,
            LeftBibId = decision.Pair.LeftBibId,
            RightBibId = decision.Pair.RightBibId,
            ActionId = (int)decision.Action,
            KeepLeftId = keepLeftId,
            KeepRightId = keepRightId,
            UpdateOnly = updateOnly
        };

        var rows = await db.QueryAsync<DecisionSummaryRow>(relatedDecisionsQuery, parameters, transaction);
        bool IsSamePair(DecisionSummaryRow row) =>
            row.LeftBibId == parameters.LeftBibId && row.RightBibId == parameters.RightBibId;

        if (updateOnly && !rows.Any(IsSamePair))
        {
            return false;
        }

        var decisions = rows.Where(row => !IsSamePair(row)).Select(r => new PairDecision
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

        return await db.QuerySingleAsync<int>($"""
            {SqlDecisionBatchTracker.SetOptions}
            UPDATE BibDedupe.DecisionQueue SET ActionId = @ActionId
            WHERE UserEmail = @UserEmail AND LeftBibId = @LeftBibId AND RightBibId = @RightBibId;
            DECLARE @Changed int = @@ROWCOUNT;
            IF @Changed = 0 AND @UpdateOnly = 0
            BEGIN
                INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
                SELECT @UserEmail, @LeftBibId, @RightBibId, @ActionId
                WHERE NOT EXISTS (
                    SELECT 1 FROM BibDedupe.PairDecisions
                    WHERE (KeptBibId = @LeftBibId AND DeletedBibId = @RightBibId)
                       OR (KeptBibId = @RightBibId AND DeletedBibId = @LeftBibId)
                );
                SET @Changed = @@ROWCOUNT;
            END;
            SELECT @Changed;
            """, parameters, transaction) == 1;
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

    public async Task<int> CountAsync(string userId) =>
        await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionQueue WHERE UserEmail = @UserEmail", new { UserEmail = userId });

    private async Task<T> MutateAsync<T>(string userId, Func<IDbTransaction, Task<T>> mutate)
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

            var result = await mutate(transaction);
            await transaction.CommitAsync();
            return result;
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
