using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

// One saved version of a work item: its state and assignee from ChangedAt until the next revision.
public sealed record WorkItemRevision(DateTimeOffset ChangedAt, string State, string? AssignedToId);

public sealed class AzureDevOpsClient
{
    private const int RevisionsPageSize = 200;

    private readonly HttpClient _http;
    private readonly AzureDevOpsOptions _opt;

    public AzureDevOpsClient(HttpClient http, IOptions<AzureDevOpsOptions> opt)
    {
        _http = http;
        _opt = opt.Value;
    }

    // Identity ID of the PAT owner, as it appears in a work item's System.AssignedTo.
    public async Task<string> GetMyIdentityIdAsync(CancellationToken ct = default)
    {
        EnsureConfigured();

        using var doc = await SendAsync(HttpMethod.Get, "_apis/connectionData?api-version=7.1-preview", null, ct);
        return doc.RootElement.GetProperty("authenticatedUser").GetProperty("id").GetString()
               ?? throw new InvalidOperationException("Azure DevOps did not return the authenticated user's ID.");
    }

    // Work items that were ever assigned to the PAT owner and either changed since `changedSince` or are active now.
    // That covers every story that could have been active on or after that date.
    public async Task<IReadOnlyList<int>> GetCandidateWorkItemIdsAsync(DateOnly changedSince, CancellationToken ct = default)
    {
        EnsureConfigured();

        var wiql = $"""
            SELECT [System.Id] FROM WorkItems
            WHERE [System.TeamProject] = @project
              AND [System.WorkItemType] = {Quote(_opt.WorkItemType)}
              AND EVER [System.AssignedTo] = @Me
              AND ([System.ChangedDate] >= '{changedSince:yyyy-MM-dd}'
                   OR [System.State] IN ({string.Join(", ", ActiveStates.Select(Quote))}))
            """;

        var path = $"{Uri.EscapeDataString(_opt.Project)}/_apis/wit/wiql?api-version=7.1";

        using var doc = await SendAsync(HttpMethod.Post, path, new { query = wiql }, ct);
        return doc.RootElement.GetProperty("workItems")
            .EnumerateArray()
            .Select(w => w.GetProperty("id").GetInt32())
            .ToList();
    }

    // Full history of a work item, oldest first.
    public async Task<IReadOnlyList<WorkItemRevision>> GetRevisionsAsync(int id, CancellationToken ct = default)
    {
        EnsureConfigured();

        var result = new List<WorkItemRevision>();

        while (true)
        {
            var path = $"_apis/wit/workItems/{id}/revisions?$top={RevisionsPageSize}&$skip={result.Count}&api-version=7.1";
            using var doc = await SendAsync(HttpMethod.Get, path, null, ct);

            var page = doc.RootElement.GetProperty("value");
            foreach (var rev in page.EnumerateArray())
            {
                var fields = rev.GetProperty("fields");

                var assignedTo = fields.TryGetProperty("System.AssignedTo", out var a) && a.ValueKind == JsonValueKind.Object &&
                                 a.TryGetProperty("id", out var aid)
                    ? aid.GetString()
                    : null;

                result.Add(new WorkItemRevision(
                    fields.GetProperty("System.ChangedDate").GetDateTimeOffset(),
                    fields.TryGetProperty("System.State", out var s) ? s.GetString() ?? "" : "",
                    assignedTo));
            }

            if (page.GetArrayLength() < RevisionsPageSize)
                break;
        }

        return result.OrderBy(r => r.ChangedAt).ToList();
    }

    public IReadOnlyList<string> ActiveStates => _opt.ActiveStates.Count > 0 ? _opt.ActiveStates : ["Active"];

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = JsonContent.Create(body);

        using var resp = await _http.SendAsync(req, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);
        var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "(none)";
        var snippet = content.Length <= 400 ? content : content[..400];

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure DevOps {method} {path} failed: {(int)resp.StatusCode} {resp.ReasonPhrase}\n{snippet}");

        // An invalid PAT typically yields 203 + an HTML sign-in page.
        if (!ctHeader.Contains("json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Azure DevOps returned '{ctHeader}' instead of JSON. Check AzureDevOps:Pat (needs Work Items Read scope).\n{snippet}");

        return JsonDocument.Parse(content);
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_opt.OrganizationUrl) ||
            string.IsNullOrWhiteSpace(_opt.Project) ||
            string.IsNullOrWhiteSpace(_opt.Pat))
        {
            throw new InvalidOperationException(
                "Schedule has WorkItem slots, so AzureDevOps:OrganizationUrl, AzureDevOps:Project and AzureDevOps:Pat are required.");
        }
    }

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";
}
