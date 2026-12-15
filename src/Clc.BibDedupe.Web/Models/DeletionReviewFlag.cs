namespace Clc.BibDedupe.Web.Models;

public sealed class DeletionReviewFlag
{
    public int BibId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? Title { get; init; }
    public required byte[] Version { get; init; }
}
