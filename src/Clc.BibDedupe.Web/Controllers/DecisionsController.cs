using System.Linq;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace Clc.BibDedupe.Web.Controllers;

[Authorize(Policy = "AuthorizedUser")]
public class DecisionsController(
    IDecisionStore store,
    IDecisionSubmissionService submissionService,
    IDecisionBatchHistoryService historyService) : Controller
{
    public async Task<IActionResult> Index()
    {
        var email = User.GetEmail();
        var batch = await submissionService.GetCurrentBatchAsync(email);
        var items = batch is null
            ? await store.GetAllAsync(email)
            : Enumerable.Empty<PairDecision>();

        var model = DecisionIndexViewModel.Create(items, batch);
        model.ContainerClass = "container-fluid";

        return View(model);
    }

    public async Task<IActionResult> Batches()
    {
        var email = User.GetEmail();
        var history = await historyService.GetHistoryAsync(email);

        var model = new DecisionBatchHistoryViewModel
        {
            Batches = history,
            ContainerClass = "container-fluid"
        };

        return View(model);
    }

    public IActionResult Review(int leftBibId, int rightBibId)
    {
        return RedirectToAction(nameof(ReviewController.Index), "Review", new { leftBibId, rightBibId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(int leftBibId, int rightBibId)
    {
        var email = User.GetEmail();

        try
        {
            await store.RemoveAsync(email, leftBibId, rightBibId);
        }
        catch (ActiveDecisionBatchExistsException)
        {
            const string message = "A submission is already in progress.";
            return Request.IsAjaxRequest() ? Conflict(new { error = message }) : Conflict(message);
        }

        return Request.IsAjaxRequest()
            ? Ok()
            : RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Submit()
    {
        var email = User.GetEmail();
        var result = await submissionService.SubmitAsync(email);

        var isAjaxRequest = Request.IsAjaxRequest();

        if (!result.Success)
        {
            var statusCode = result.BatchStatus is not null
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status400BadRequest;

            if (isAjaxRequest)
            {
                return StatusCode(statusCode, new { error = result.ErrorMessage, startedAt = result.BatchStatus?.StartedAt });
            }

            TempData["Error"] = result.ErrorMessage;
            return RedirectToAction(nameof(Index));
        }

        return isAjaxRequest
            ? Ok(new { startedAt = result.BatchStatus?.StartedAt })
            : RedirectToAction(nameof(Index));
    }
}
