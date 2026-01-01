using System.Text.Json;

public sealed record TimeEntryInfo(string? EntryId, string? Note, JsonElement Raw);