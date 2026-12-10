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

    private List<PairDecision> Load()
    {
        var json = Session.GetString(SessionKey);
        var items = string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<PairDecision>>(json) ?? [];
        foreach (var item in items)
        {
            item.QueueVersion ??= Guid.Empty.ToByteArray();
        }
        return items;
    }

    private void Save(List<PairDecision> items) =>
        Session.SetString(SessionKey, JsonSerializer.Serialize(items));

    public Task AddAsync(string userId, PairDecision decision) => SaveAsync(decision);

    public Task<bool> TryAddAsync(string userId, PairDecision decision) => SaveAsync(decision, insertOnly: true);

    public Task<bool> UpdateAsync(string userId, PairDecision decision, byte[] expectedVersion) =>
        expectedVersion is { Length: 16 } ? SaveAsync(decision, expectedVersion: expectedVersion) : Task.FromResult(false);

    private Task<bool> SaveAsync(PairDecision decision, bool insertOnly = false, byte[]? expectedVersion = null)
    {
        var items = Load();
        var existing = items.FirstOrDefault(d =>
            d.Pair.LeftBibId == decision.Pair.LeftBibId &&
            d.Pair.RightBibId == decision.Pair.RightBibId);
        if ((insertOnly && existing is not null) ||
            (expectedVersion is not null && existing?.QueueVersion?.SequenceEqual(expectedVersion) != true))
        {
            return Task.FromResult(false);
        }

        if (existing is null)
        {
            existing = decision.Clone();
            items.Add(existing);
        }
        else if (expectedVersion is null)
        {
            existing.Pair = decision.Pair.Clone();
        }
        existing.Action = decision.Action;
        existing.QueueVersion = Guid.NewGuid().ToByteArray();

        DecisionConflictValidator.EnsureNoMergeConflicts(items);

        Save(items);
        return Task.FromResult(true);
    }

    public Task<IEnumerable<PairDecision>> GetAllAsync(string userId) =>
        Task.FromResult<IEnumerable<PairDecision>>(Load());

    public Task<bool> RemoveAsync(string userId, int leftBibId, int rightBibId, byte[] expectedVersion)
    {
        var items = Load();
        var removed = items.RemoveAll(d => d.Pair.LeftBibId == leftBibId && d.Pair.RightBibId == rightBibId
            && d.QueueVersion!.SequenceEqual(expectedVersion));
        if (removed == 0)
        {
            return Task.FromResult(false);
        }

        Save(items);
        return Task.FromResult(true);
    }

    public Task<int> CountAsync(string userId) => Task.FromResult(Load().Count);

    public Task<PairDecision?> GetAsync(string userId, int leftBibId, int rightBibId)
    {
        var items = Load();
        var decision = items.FirstOrDefault(d => d.Pair.LeftBibId == leftBibId && d.Pair.RightBibId == rightBibId);
        return Task.FromResult(decision?.Clone());
    }
}
