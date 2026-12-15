using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Clc.BibDedupe.Web.Models;
using Microsoft.AspNetCore.Http;

namespace Clc.BibDedupe.Web.Services;

public class SessionDecisionStore(IHttpContextAccessor accessor) : IDecisionStore
{
    private const string SessionKey = "DecisionCart";
    private ISession Session => accessor.HttpContext!.Session;

    private List<PairDecision> Load(string userId)
    {
        var json = Session.GetString($"{SessionKey}:{userId}");
        var items = string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<PairDecision>>(json) ?? [];
        foreach (var item in items)
        {
            item.QueueVersion ??= Guid.Empty.ToByteArray();
        }
        return items;
    }

    private void Save(string userId, List<PairDecision> items) =>
        Session.SetString($"{SessionKey}:{userId}", JsonSerializer.Serialize(items));

    public Task<bool> TryAddAsync(string userId, PairDecision decision) => SaveAsync(userId, decision, expectedVersion: null);

    public Task<bool> UpdateAsync(string userId, PairDecision decision, byte[] expectedVersion) =>
        expectedVersion is { Length: 16 } ? SaveAsync(userId, decision, expectedVersion: expectedVersion) : Task.FromResult(false);

    private Task<bool> SaveAsync(string userId, PairDecision decision, byte[]? expectedVersion)
    {
        var items = Load(userId);
        var existing = items.FirstOrDefault(d =>
            d.Pair.LeftBibId == decision.Pair.LeftBibId &&
            d.Pair.RightBibId == decision.Pair.RightBibId);
        if (expectedVersion is null ? existing is not null : existing?.QueueVersion?.SequenceEqual(expectedVersion) != true)
        {
            return Task.FromResult(false);
        }

        if (existing is null)
        {
            existing = decision.Clone();
            items.Add(existing);
        }
        existing.Action = decision.Action;
        existing.QueueVersion = Guid.NewGuid().ToByteArray();

        DecisionConflictValidator.EnsureNoMergeConflicts(items);

        Save(userId, items);
        return Task.FromResult(true);
    }

    public Task<IEnumerable<PairDecision>> GetAllAsync(string userId) =>
        Task.FromResult<IEnumerable<PairDecision>>(Load(userId));

    public Task<bool> RemoveAsync(string userId, int leftBibId, int rightBibId, byte[] expectedVersion)
    {
        var items = Load(userId);
        var removed = items.RemoveAll(d => d.Pair.LeftBibId == leftBibId && d.Pair.RightBibId == rightBibId
            && d.QueueVersion!.SequenceEqual(expectedVersion));
        if (removed == 0)
        {
            return Task.FromResult(false);
        }

        Save(userId, items);
        return Task.FromResult(true);
    }

    // Session mode has no batch processing or reservations.
    public Task<int> CountPendingAsync(string userId) => CountAsync(userId);

    public Task<int> CountAsync(string userId) => Task.FromResult(Load(userId).Count);

    public Task<PairDecision?> GetAsync(string userId, int leftBibId, int rightBibId)
    {
        var items = Load(userId);
        var decision = items.FirstOrDefault(d => d.Pair.LeftBibId == leftBibId && d.Pair.RightBibId == rightBibId);
        return Task.FromResult(decision?.Clone());
    }
}
