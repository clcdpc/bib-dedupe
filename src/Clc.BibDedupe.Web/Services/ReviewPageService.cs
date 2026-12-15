using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public class ReviewPageService(
    IRecordLoader loader,
    IBibDupePairRepository repository,
    IDecisionStore decisionStore,
    INextPairResolver nextPairResolver,
    IBibliographicLinkBuilder linkBuilder,
    IDataProtectionProvider protection,
    IDeletionReviewFlagStore? flags = null) : IReviewPageService
{
    public async Task<ReviewPageResult?> BuildAsync(string userEmail, int? leftBibId, int? rightBibId)
    {
        var reviewPair = await GetReviewPairAsync(userEmail, leftBibId, rightBibId);
        if (reviewPair is null)
        {
            return null;
        }

        var (leftRecord, rightRecord) = await loader.LoadAsync(reviewPair.LeftBibId, reviewPair.RightBibId);
        var validActions = await repository.GetValidActionsAsync(reviewPair.LeftBibId, reviewPair.RightBibId, userEmail);

        var existingDecisionAction = reviewPair.ExistingDecision?.Action;
        var isReReview = existingDecisionAction is not null;

        var flagged = flags is null ? null :
            await flags.GetFlaggedIdsAsync(userEmail, reviewPair.LeftBibId, reviewPair.RightBibId);

        ReviewFlag Header(int bibId, RecordData record)
        {
            if (flagged is null) return new(bibId);
            if (flagged.Contains(bibId)) return new(bibId, Flagged: true);
            if (record.Holdings != HoldingsOutcome.Empty || record.Items.Count != 0) return new(bibId);

            var protector = FlagProtector(userEmail, reviewPair.LeftBibId, reviewPair.RightBibId);
            return new(bibId, Token: protector.Protect(bibId.ToString()));
        }

        var model = new IndexViewModel
        {
            LeftFlag = Header(reviewPair.LeftBibId, leftRecord),
            RightFlag = Header(reviewPair.RightBibId, rightRecord),
            LeftBibId = reviewPair.LeftBibId,
            RightBibId = reviewPair.RightBibId,
            LeftTitle = reviewPair.Pair.LeftTitle,
            RightTitle = reviewPair.Pair.RightTitle,
            LeftBibXml = RenderRecord(leftRecord, reviewPair.LeftBibId),
            RightBibXml = RenderRecord(rightRecord, reviewPair.RightBibId),
            LeftItems = leftRecord.Items,
            RightItems = rightRecord.Items,
            Matches = PairMatch.CloneList(reviewPair.Pair.Matches),
            LeftHoldCount = reviewPair.Pair.LeftHoldCount,
            RightHoldCount = reviewPair.Pair.RightHoldCount,
            TotalHoldCount = reviewPair.Pair.TotalHoldCount,
            ValidActions = validActions.ToHashSet(),
            IsReReview = isReReview,
            ExistingDecisionAction = existingDecisionAction,
            QueueVersion = reviewPair.ExistingDecision?.QueueVersion
        };

        return new ReviewPageResult
        {
            LeftBibId = reviewPair.LeftBibId,
            RightBibId = reviewPair.RightBibId,
            Model = model
        };
    }

    // Bind the target to this rendered pair without relying on a session pointer shared across tabs.
    private IDataProtector FlagProtector(string email, int left, int right) =>
        protection.CreateProtector("DeletionReviewFlag.v1", email, $"{left}:{right}");

    public async Task<FlagResult> FlagAsync(string userEmail, int left, int right, int bibId, string token)
    {
        if (flags is null || string.IsNullOrWhiteSpace(userEmail) || userEmail.Length > 256 ||
            left <= 0 || right <= 0 || left == right || (bibId != left && bibId != right) || string.IsNullOrEmpty(token))
        {
            return FlagResult.Invalid;
        }

        try
        {
            if (FlagProtector(userEmail, left, right).Unprotect(token) != bibId.ToString())
                return FlagResult.Invalid;
        }
        catch (CryptographicException)
        {
            return FlagResult.Invalid;
        }

        var review = await GetReviewPairAsync(userEmail, left, right);
        if (review is null) return FlagResult.Unavailable;

        var outcome = loader.CheckHoldings(bibId);
        if (outcome == HoldingsOutcome.HasItems) return FlagResult.HasItems;
        if (outcome != HoldingsOutcome.Empty) return FlagResult.Unverified;

        await flags.SaveAsync(userEmail, bibId, bibId == left ? review.Pair.LeftTitle : review.Pair.RightTitle);
        return FlagResult.Saved;
    }

    private string RenderRecord(RecordData record, int bibId) =>
        MarcXmlRenderer.TransformFile(record.BibXml, "marc-to-html.xslt", bibId, linkBuilder.BuildLink(bibId));

    private async Task<ReviewPair?> GetReviewPairAsync(string userEmail, int? leftBibId, int? rightBibId)
    {
        BibDupePair? nextPair = null;
        if (leftBibId is null || rightBibId is null)
        {
            nextPair = await nextPairResolver.GetNextPairForUserAsync(userEmail, filters: null);
            if (nextPair is null)
            {
                return null;
            }
            leftBibId = nextPair.LeftBibId;
            rightBibId = nextPair.RightBibId;
        }

        var existingDecision = await decisionStore.GetAsync(userEmail, leftBibId.Value, rightBibId.Value);
        if (existingDecision is not null)
        {
            return existingDecision.CatalogDetailsAvailable
                ? new ReviewPair(leftBibId.Value, rightBibId.Value, existingDecision.Pair.Clone(), existingDecision)
                : null;
        }

        var pair = nextPair ?? await repository.GetByBibIdsAsync(leftBibId.Value, rightBibId.Value, userEmail);
        return pair is null ? null : new ReviewPair(leftBibId.Value, rightBibId.Value, pair.Clone(), null);
    }

    private sealed record ReviewPair(
        int LeftBibId,
        int RightBibId,
        BibDupePair Pair,
        PairDecision? ExistingDecision);
}
