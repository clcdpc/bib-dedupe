using System;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Extensions;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Clc.BibDedupe.Web.Controllers;

[Authorize(Policy = "AuthorizedUser")]
[Route("review")]
public class ReviewController(
    IBibDupePairRepository repository,
    IDecisionStore decisionStore,
    ICurrentPairStore currentPairStore,
    IPairAssignmentStore pairAssignmentStore,
    IReviewPageService reviewPageService,
    IPostDecisionNavigationService postDecisionNavigationService) : Controller
{
    [HttpGet]
    [HttpGet("{leftBibId:int}/{rightBibId:int}")]
    public async Task<IActionResult> Index(int? leftBibId, int? rightBibId)
    {
        var userEmail = User.GetEmail();
        var reviewPage = await reviewPageService.BuildAsync(userEmail, leftBibId, rightBibId);

        if (reviewPage is null)
        {
            await currentPairStore.ClearAsync(userEmail);
            return View(new IndexViewModel());
        }

        // Keep session/assignment lifecycle explicit at the controller boundary.
        await currentPairStore.SetAsync(userEmail, new CurrentPair
        {
            LeftBibId = reviewPage.LeftBibId,
            RightBibId = reviewPage.RightBibId
        });

        await pairAssignmentStore.AssignAsync(userEmail, reviewPage.LeftBibId, reviewPage.RightBibId);

        return View(reviewPage.Model);
    }

    [HttpPost("resolve")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resolve(
        [FromForm] string action,
        [FromForm] int leftBibId,
        [FromForm] int rightBibId)
    {
        if (!Enum.TryParse(action, out BibDupePairAction parsed) || !Enum.IsDefined(parsed))
        {
            return BadRequest();
        }

        var userEmail = User.GetEmail();
        var pair = await repository.GetByBibIdsAsync(leftBibId, rightBibId, userEmail);
        var decision = pair is not null
            ? CreateDecisionFromPair(pair, parsed)
            : await decisionStore.GetAsync(userEmail, leftBibId, rightBibId);

        var isReReview = pair is null;
        try
        {
            if (decision is null)
            {
                return Conflict(new { error = "Pair is not available for this user." });
            }

            decision.Action = parsed;
            if (!isReReview)
            {
                await decisionStore.AddAsync(userEmail, decision);
            }
            else if (!await decisionStore.UpdateAsync(userEmail, decision))
            {
                return Conflict(new { error = "Pair is no longer in your decision queue." });
            }
        }
        catch (ActiveDecisionBatchExistsException)
        {
            return Conflict(new { error = "A submission is already in progress." });
        }
        catch (DecisionConflictException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        finally
        {
            await pairAssignmentStore.ReleaseAsync(userEmail, leftBibId, rightBibId);
            await currentPairStore.ClearAsync(userEmail);
        }

        var navigation = await postDecisionNavigationService.GetNavigationAsync(
            userEmail,
            isReReview,
            (leftBibId, rightBibId),
            (nextLeftBibId, nextRightBibId) => Url.Action(nameof(Index), new { leftBibId = nextLeftBibId, rightBibId = nextRightBibId }),
            () => Url.Action(nameof(Index)),
            () => Url.Action("Index", "Decisions"),
            () => Url.Action("Index", "Pairs"));

        return Ok(new
        {
            nextPairUrl = navigation.NextPairUrl,
            hasNextPair = navigation.HasNextPair,
            reReview = navigation.ReReview
        });
    }

    private static PairDecision CreateDecisionFromPair(BibDupePair pair, BibDupePairAction action) => new()
    {
        Pair = pair.Clone(),
        Action = action
    };
}
