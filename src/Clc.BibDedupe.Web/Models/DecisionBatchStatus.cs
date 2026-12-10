namespace Clc.BibDedupe.Web.Models;

public record DecisionBatchStatus
{
    public int BatchId { get; init; }
    public required string JobId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? DispatchStartedAt { get; init; }
    public DateTimeOffset? ExecutionStartedAt { get; init; }
    public Guid? ExecutionClaimAttemptId { get; init; }
    public DateTimeOffset? ProcessingStartedAt { get; init; }
    public DateTimeOffset? ProcessingFinishedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public DateTimeOffset? FailedAt { get; init; }
    public string? FailureMessage { get; init; }

    public bool IsCompleted => CompletedAt.HasValue;
    public bool IsFailed => FailedAt.HasValue;
    public bool IsTerminal => IsCompleted || IsFailed;

    internal static string LimitFailureMessage(string message) => message[..Math.Min(message.Length, 1024)];
}
