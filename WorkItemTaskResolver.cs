using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

public sealed record WorkItemTask(int WorkItemId, TaskInfo Task);

// Maps "user stories active on date X" to the TimeCamp tasks the business automation created for them.
public sealed class WorkItemTaskResolver
{
    private readonly AzureDevOpsClient _devOps;
    private readonly TimeCampClient _timeCamp;
    private readonly AzureDevOpsOptions _opt;
    private readonly Dictionary<DateOnly, IReadOnlyList<WorkItemTask>> _cache = new();
    private readonly HashSet<int> _warned = new();
    private IReadOnlyList<TaskInfo>? _tasks;
    private Dictionary<string, string>? _paths;

    public WorkItemTaskResolver(AzureDevOpsClient devOps, TimeCampClient timeCamp, IOptions<AzureDevOpsOptions> opt)
    {
        _devOps = devOps;
        _timeCamp = timeCamp;
        _opt = opt.Value;
    }

    public async Task<IReadOnlyList<WorkItemTask>> GetActiveTasksAsync(DateOnly date, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(date, out var cached))
            return cached;

        var asOfTime = TimeOnly.ParseExact(_opt.AsOfTime, "HH:mm", CultureInfo.InvariantCulture);
        DateTimeOffset? asOf = new DateTimeOffset(date.ToDateTime(asOfTime, DateTimeKind.Local));
        if (asOf > DateTimeOffset.UtcNow)
            asOf = null; // ASOF can't look into the future; use current state.

        var ids = await _devOps.GetActiveWorkItemIdsAsync(asOf, ct);
        _tasks ??= await _timeCamp.ListTasksAsync(ct);
        _paths ??= TaskPaths.Build(_tasks);

        var result = new List<WorkItemTask>();
        foreach (var id in ids.Order())
        {
            var matches = FindTasks(_tasks, id);

            if (matches.Count == 0)
            {
                if (_warned.Add(id))
                    Console.WriteLine($"WARN\tWork item {id} is active but has no TimeCamp task; ignoring it.");
                continue;
            }

            var inRoot = matches.Where(t => IsUnderRoot(_paths[t.Id])).ToList();
            if (inRoot.Count == 0)
            {
                if (_warned.Add(id))
                    Console.WriteLine($"WARN\tWork item {id} is active but its TimeCamp task is outside '{_opt.TimeCampTaskRoot}'; ignoring it ({_paths[matches[0].Id]}).");
                continue;
            }

            matches = inRoot;

            // The automation sometimes creates the same task twice; pick one deterministically.
            var chosen = matches
                .OrderBy(t => t.Archived)
                .ThenBy(t => long.TryParse(t.Id, out var n) ? n : long.MaxValue)
                .First();

            if (matches.Count > 1 && _warned.Add(id))
            {
                Console.WriteLine(
                    $"WARN\tWork item {id} has {matches.Count} TimeCamp tasks ({string.Join(", ", matches.Select(t => t.Id))}); using {chosen.Id}.");
            }

            result.Add(new WorkItemTask(id, chosen));
        }

        _cache[date] = result;
        return result;
    }

    private bool IsUnderRoot(string path)
    {
        var root = _opt.TimeCampTaskRoot.Trim();
        return root.Length == 0 ||
               path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(root + " / ", StringComparison.OrdinalIgnoreCase);
    }

    private static List<TaskInfo> FindTasks(IReadOnlyList<TaskInfo> tasks, int id)
    {
        // Automation-created tasks carry external_task_id "ado-<project-guid>-<work item id>".
        var byExternalId = tasks
            .Where(t => t.ExternalTaskId is { } ext &&
                        ext.StartsWith("ado-", StringComparison.OrdinalIgnoreCase) &&
                        ext.EndsWith($"-{id}", StringComparison.Ordinal))
            .ToList();

        if (byExternalId.Count > 0)
            return byExternalId;

        // Fallback for tasks without an external id: name starts with the ID, e.g. "114909 - Title".
        var namePattern = new Regex($@"^\s*{id}(?!\d)");
        return tasks.Where(t => namePattern.IsMatch(t.Name)).ToList();
    }
}
