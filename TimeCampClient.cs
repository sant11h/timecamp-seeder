using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

public sealed class TimeCampClient
{
    private readonly HttpClient _http;
    private readonly TimeCampOptions _opt;

    public TimeCampClient(HttpClient http, IOptions<TimeCampOptions> opt)
    {
        _http = http;
        _opt = opt.Value;
    }

    public async Task<JsonElement> GetMeAsync(CancellationToken ct = default)
        => await GetJsonAsync("me", ct);

    public async Task<IReadOnlyList<TaskInfo>> ListTasksAsync(CancellationToken ct = default)
    {
        var root = await GetJsonAsync(_opt.TasksEndpoint.TrimStart('/'), ct);

        // Tasks often come as an object keyed by ID -> task object.
        var tasks = new List<TaskInfo>();

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                var obj = prop.Value;
                var id = GetString(obj, "task_id")
                         ?? GetString(obj, "taskId")
                         ?? GetString(obj, "id")
                         ?? prop.Name;

                var name = GetString(obj, "name") ?? "(no name)";
                var parentId = GetString(obj, "parent_id") ?? GetString(obj, "parentId");

                tasks.Add(new TaskInfo(id, name, parentId, GetString(obj, "external_task_id"), GetString(obj, "archived") == "1"));
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var obj in root.EnumerateArray())
            {
                var id = GetString(obj, "task_id")
                         ?? GetString(obj, "taskId")
                         ?? GetString(obj, "id")
                         ?? "";

                if (string.IsNullOrWhiteSpace(id)) continue;

                var name = GetString(obj, "name") ?? "(no name)";
                var parentId = GetString(obj, "parent_id") ?? GetString(obj, "parentId");
                tasks.Add(new TaskInfo(id, name, parentId, GetString(obj, "external_task_id"), GetString(obj, "archived") == "1"));
            }
        }

        return tasks;
    }

    public async Task<IReadOnlyList<TimeEntryInfo>> ListTimeEntriesAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        // Ibexa-style integrations call "From Date" / "To Date" filters; most implementations use `from`/`to` query params.
        var qs = $"?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";
        var path = _opt.TimeEntriesEndpoint.TrimStart('/') + qs;

        var root = await GetJsonAsync(path, ct);
        var list = new List<TimeEntryInfo>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var obj in root.EnumerateArray())
            {
                var entryId = GetString(obj, "entry_id") ?? GetString(obj, "id");
                var note = GetString(obj, "description") ?? GetString(obj, "note");
                list.Add(new TimeEntryInfo(entryId, note, obj));
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            // Sometimes API returns object keyed by entry id.
            foreach (var prop in root.EnumerateObject())
            {
                var obj = prop.Value;
                var entryId = GetString(obj, "entry_id") ?? GetString(obj, "id") ?? prop.Name;
                var note = GetString(obj, "description") ?? GetString(obj, "note");
                list.Add(new TimeEntryInfo(entryId, note, obj));
            }
        }

        return list;
    }

    public async Task<JsonElement> CreateTimeEntryAsync(CreateTimeEntryRequest request, CancellationToken ct = default)
    {
        var path = _opt.TimeEntriesEndpoint.TrimStart('/');

        using var resp = await _http.PostAsJsonAsync(path, request, cancellationToken: ct);
        var content = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"CreateTimeEntry failed: {(int)resp.StatusCode} {resp.ReasonPhrase}\n{content}");

        using var doc = JsonDocument.Parse(content);
        return doc.RootElement.Clone();
    }
    
    private async Task<JsonElement> GetJsonAsync(string relative, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(relative, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);

        var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "(none)";
        var snippet = content.Length <= 400 ? content : content[..400];

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GET {relative} failed: {(int)resp.StatusCode} {resp.ReasonPhrase}\nContent-Type: {ctHeader}\n{snippet}");

        // If it isn't JSON, don't even try to parse it.
        if (!ctHeader.Contains("json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Expected JSON but got Content-Type '{ctHeader}'. You're probably getting an HTML login/error page.\n" +
                $"First 400 chars:\n{snippet}");

        try
        {
            using var doc = JsonDocument.Parse(content);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Response claimed to be JSON but parsing failed.\nContent-Type: {ctHeader}\nFirst 400 chars:\n{snippet}",
                ex);
        }
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(name, out var p)) return null;

        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.TryGetInt64(out var n) ? n.ToString() : p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => p.GetRawText()
        };
    }
}