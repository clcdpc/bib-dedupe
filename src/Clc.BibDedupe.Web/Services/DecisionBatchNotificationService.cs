using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Options;
using Microsoft.Extensions.Options;

namespace Clc.BibDedupe.Web.Services;

public class DecisionBatchNotificationService(
    IEmailSender emailSender,
    IOptions<DecisionBatchNotificationOptions> options) : IDecisionBatchNotificationService
{
    public async Task NotifyCompletedAsync(string userEmail, DecisionProcessingSummary summary, DateTimeOffset completedAt)
    {
        if (!CanSend())
        {
            return;
        }

        var body = BuildSummaryBody(new BuildSummaryBodyContext("completed", completedAt, summary, false, null));
        await emailSender.SendAsync(userEmail, "Decision batch completed", body);
    }

    public async Task NotifyFailedAsync(string userEmail, DecisionProcessingSummary? summary, DateTimeOffset failedAt, string failureMessage)
    {
        if (!CanSend())
        {
            return;
        }

        var body = BuildFailureBody(failedAt, summary, failureMessage);
        await emailSender.SendAsync(userEmail, "Decision batch failed", body);
    }

    private record BuildSummaryBodyContext(string Status, DateTimeOffset Timestamp, DecisionProcessingSummary Summary, bool IncludeError, string? ErrorMessage);

    private static string BuildSummaryBody(BuildSummaryBodyContext context)
    {
        var body = $"""
Decision batch processing {context.Status} at {context.Timestamp:O}.

Summary:
- Total decisions: {context.Summary.TotalDecisions}
- Succeeded: {context.Summary.SucceededCount}
- Failed: {context.Summary.FailedCount}
""";

        if (context.IncludeError)
        {
            body += $"""

Error:
{context.ErrorMessage}
""";
        }

        return body;
    }

    private static string BuildFailureBody(DateTimeOffset failedAt, DecisionProcessingSummary? summary, string failureMessage)
    {
        var summaryBody = summary is null
            ? """
Summary:
- Total decisions: unavailable
- Succeeded: unavailable
- Failed: unavailable
"""
            : $"""
Summary:
- Total decisions: {summary.TotalDecisions}
- Succeeded: {summary.SucceededCount}
- Failed: {summary.FailedCount}
""";

        return $"""
Decision batch processing failed at {failedAt:O}.

{summaryBody}

Error:
{failureMessage}
""";
    }

    private bool CanSend() => options.Value.Enabled && !string.IsNullOrWhiteSpace(options.Value.SenderEmail);
}
