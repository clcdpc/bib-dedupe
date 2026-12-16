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
    IDecisionBatchHistoryService historyService,
    IDeletionReviewFlagStore? flags = null,
    ILogger<DecisionsController>? logger = null) : Controller
{
    private const string RefreshQueue = "Refresh the Decisions page and review the queue before trying again.";

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> PendingCount()
    {
        var email = User.GetEmail();
        if (string.IsNullOrWhiteSpace(email)) return Forbid();

        return Ok(new { count = await store.CountPendingAsync(email) });
    }

    public async Task<IActionResult> Index()
    {
        var email = User.GetEmail();
        var batch = await submissionService.GetCurrentBatchAsync(email);
        var items = batch is null
            ? await store.GetAllAsync(email)
            : Enumerable.Empty<PairDecision>();

        var model = DecisionIndexViewModel.Create(items, batch, flags is null ? [] : await flags.GetAllAsync(email));
        model.ContainerClass = "container-fluid";

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveFlag([FromForm] int bibId, [FromForm] string? flagVersion)
    {
        var email = User.GetEmail();
        if (flags is null || string.IsNullOrWhiteSpace(email) || !ModelState.IsValid || bibId <= 0 ||
            !DecisionQueueSnapshot.TryParseVersion(flagVersion, out var version))
        {
            return QueueError(StatusCodes.Status400BadRequest, RefreshQueue);
        }

        if (await flags.RemoveAsync(email, bibId, version))
            TempData["FlagRemoved"] = $"Removed the deletion-review flag for Bib {bibId}.";
        else
            TempData["Error"] = "The flag changed or was already removed. Review the current flags.";

        return RedirectToAction(nameof(Index));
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
    public async Task<IActionResult> Remove(int leftBibId, int rightBibId, [FromForm] string? queueVersion)
    {
        if (!ModelState.IsValid || !DecisionQueueSnapshot.TryParseVersion(queueVersion, out var version))
        {
            return QueueError(StatusCodes.Status400BadRequest, RefreshQueue);
        }

        var email = User.GetEmail();

        try
        {
            if (!await store.RemoveAsync(email, leftBibId, rightBibId, version))
            {
                return QueueError(StatusCodes.Status409Conflict, $"The queued decision changed or was removed. {RefreshQueue}");
            }
        }
        catch (ActiveDecisionBatchExistsException)
        {
            const string message = "A submission is already in progress.";
            return Request.IsAjaxRequest() ? Conflict(new { error = message }) : Conflict(message);
        }

        if (!Request.IsAjaxRequest()) return RedirectToAction(nameof(Index));

        int? pendingCount = null;
        try
        {
            pendingCount = await store.CountPendingAsync(email);
        }
        catch (Exception ex)
        {
            // Removal already committed. Leave the warning intact until the next refresh.
            logger?.LogWarning(ex, "Could not refresh the pending count after removing a decision.");
        }

        return Ok(new { pendingCount });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Submit([FromForm] string? queueSnapshot)
    {
        if (!ModelState.IsValid || !DecisionQueueSnapshot.TryParse(queueSnapshot, out var snapshot))
        {
            return QueueError(StatusCodes.Status400BadRequest, RefreshQueue);
        }

        var email = User.GetEmail();
        var result = await submissionService.SubmitAsync(email, snapshot);

        if (result.IsQueueChanged)
        {
            return QueueError(StatusCodes.Status409Conflict, result.ErrorMessage!);
        }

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

    private IActionResult QueueError(int statusCode, string message) =>
        Request.IsAjaxRequest() ? StatusCode(statusCode, new { error = message }) : StatusCode(statusCode, message);
}
