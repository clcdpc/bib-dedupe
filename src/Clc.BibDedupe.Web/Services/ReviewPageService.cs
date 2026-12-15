using System.Collections.Generic;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public class ReviewPageService(
    IRecordLoader loader,
    IBibDupePairRepository repository,
    IDecisionStore decisionStore,
    INextPairResolver nextPairResolver,
    IBibliographicLinkBuilder linkBuilder) : IReviewPageService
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

        var model = new IndexViewModel
        {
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
