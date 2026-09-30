public sealed class ScheduleItem
{
    public required string From { get; set; }          // "08:00"
    public required string To { get; set; }            // "09:00"

    // Strongly recommended: use TaskId.
    public string? TaskId { get; set; }

    // Optional: exact full path lookup (slower + brittle). Prefer TaskId.
    public string? Task { get; set; }

    public string? Note { get; set; }

    // "WorkItem": the slot is split across the Azure DevOps user stories active that day.
    public string? Source { get; set; }

    // Used for WorkItem slots when no active user story is found for the day.
    public string? FallbackTaskId { get; set; }

    public bool IsWorkItemSlot => Source switch
    {
        null or "" => false,
        _ when Source.Equals("WorkItem", StringComparison.OrdinalIgnoreCase) => true,
        _ => throw new InvalidOperationException($"Unknown schedule item Source '{Source}'. Supported: WorkItem.")
    };
}
