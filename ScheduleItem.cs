public sealed class ScheduleItem
{
    public required string From { get; set; }          // "08:00"
    public required string To { get; set; }            // "09:00"

    // Strongly recommended: use TaskId.
    public string? TaskId { get; set; }

    // Optional: exact full path lookup (slower + brittle). Prefer TaskId.
    public string? Task { get; set; }

    public string? Note { get; set; }
}