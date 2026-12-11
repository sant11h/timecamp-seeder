public sealed class TimeCampOptions
{
    public string BaseUrl { get; set; } = "https://www.timecamp.com/third_party/api";
    public string Token { get; set; } = "";
    public bool SkipArgentinaImmovableHolidays { get; set; }
    public DateOnly[] SkipDates { get; set; } = [];

    public string TasksEndpoint { get; set; } = "/tasks";

    // Change this if your account uses a different path (common alternatives: "/entries").
    public string TimeEntriesEndpoint { get; set; } = "/time_entries";

    // Deterministic note marker prefix for idempotency.
    public string SeedNotePrefix { get; set; } = "[tc-seed]";
}
