using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

public sealed class AzureDevOpsClient
{
    private readonly HttpClient _http;
    private readonly AzureDevOpsOptions _opt;

    public AzureDevOpsClient(HttpClient http, IOptions<AzureDevOpsOptions> opt)
    {
        _http = http;
        _opt = opt.Value;
    }

    // Work items assigned to the PAT owner that were in an active state at `asOf` (null = right now).
    public async Task<IReadOnlyList<int>> GetActiveWorkItemIdsAsync(DateTimeOffset? asOf, CancellationToken ct = default)
    {
        EnsureConfigured();

        var states = _opt.ActiveStates.Count > 0 ? _opt.ActiveStates : ["Active"];
        var wiql = $"""
            SELECT [System.Id] FROM WorkItems
            WHERE [System.TeamProject] = @project
              AND [System.WorkItemType] = {Quote(_opt.WorkItemType)}
              AND [System.AssignedTo] = @Me
              AND [System.State] IN ({string.Join(", ", states.Select(Quote))})
            """;

        if (asOf is not null)
            wiql += $"\nASOF '{asOf.Value.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fff}Z'";

        var path = $"{Uri.EscapeDataString(_opt.Project)}/_apis/wit/wiql?api-version=7.1";

        using var resp = await _http.PostAsJsonAsync(path, new { query = wiql }, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);
        var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "(none)";
        var snippet = content.Length <= 400 ? content : content[..400];

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure DevOps WIQL failed: {(int)resp.StatusCode} {resp.ReasonPhrase}\n{snippet}");

        // An invalid PAT typically yields 203 + an HTML sign-in page.
        if (!ctHeader.Contains("json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Azure DevOps returned '{ctHeader}' instead of JSON. Check AzureDevOps:Pat (needs Work Items Read scope).\n{snippet}");

        using var doc = JsonDocument.Parse(content);
        return doc.RootElement.GetProperty("workItems")
            .EnumerateArray()
            .Select(w => w.GetProperty("id").GetInt32())
            .ToList();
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
