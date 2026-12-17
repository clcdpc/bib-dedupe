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
            return leftBibId.HasValue && rightBibId.HasValue
                ? View("Unavailable")
                : View(new IndexViewModel());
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

    [HttpPost("flag")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Flag([FromForm] int leftBibId, [FromForm] int rightBibId,
        [FromForm] int bibId, [FromForm] string token)
    {
        if (!ModelState.IsValid) return BadRequest(new { error = "Refresh Review and try again." });

        var result = await reviewPageService.FlagAsync(User.GetEmail(), leftBibId, rightBibId, bibId, token);
        return result switch
        {
            FlagResult.Saved => Ok(new { flagged = true }),
            FlagResult.HasItems => Conflict(new { error = "This bib now has items. Refresh Review to see them." }),
            FlagResult.Unverified => StatusCode(503, new { error = "Holdings could not be verified. Try again." }),
            FlagResult.Unavailable => Conflict(new { error = "This pair is no longer available. Refresh Review." }),
            _ => BadRequest(new { error = "Refresh Review and try again." })
        };
    }

    [HttpPost("resolve")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resolve(
        [FromForm] string action,
        [FromForm] int leftBibId,
        [FromForm] int rightBibId,
        [FromForm] bool? isReReview,
        [FromForm] string? queueVersion = null)
    {
        if (isReReview is not bool reReview || !ModelState.IsValid ||
            !Enum.TryParse(action, out BibDupePairAction parsed) || !Enum.IsDefined(parsed))
        {
            return BadRequest(new { error = "Refresh the review page and try again." });
        }

        var userEmail = User.GetEmail();
        try
        {
            if (reReview)
            {
                if (!DecisionQueueSnapshot.TryParseVersion(queueVersion, out var version))
                {
                    return BadRequest(new { error = "Refresh the review page and try again." });
                }

                var decision = new PairDecision
                {
                    Pair = new BibDupePair { LeftBibId = leftBibId, RightBibId = rightBibId },
                    Action = parsed
                };
                if (!await decisionStore.UpdateAsync(userEmail, decision, version))
                {
                    return Conflict(new { error = "The queued decision changed or was removed. Refresh the review page and try again." });
                }
            }
            else
            {
                var pair = await repository.GetByBibIdsAsync(leftBibId, rightBibId, userEmail);
                if (pair is null)
                {
                    return Conflict(new { error = "Pair is not available for this user." });
                }

                if (!await decisionStore.TryAddAsync(userEmail, CreateDecisionFromPair(pair, parsed)))
                {
                    return Conflict(new { error = "This pair is already queued or processed. Refresh the review page and try again." });
                }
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
            reReview,
            (leftBibId, rightBibId),
            (nextLeftBibId, nextRightBibId) => Url.Action(nameof(Index), new { leftBibId = nextLeftBibId, rightBibId = nextRightBibId }),
            () => Url.Action(nameof(Index)),
            () => Url.Action("Index", "Decisions"),
            () => Url.Action("Index", "Pairs"));

        return Ok(new
        {
            saved = true,
            leftBibId,
            rightBibId,
            action = parsed.ToString(),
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
