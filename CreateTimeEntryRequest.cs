public sealed record CreateTimeEntryRequest(
    string date,      // "YYYY-MM-DD"
    string start,     // "YYYY-MM-DD HH:mm:ss"
    string end,       // "YYYY-MM-DD HH:mm:ss"
    int duration,     // seconds
    string note,
    string task_id
);