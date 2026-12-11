using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

public sealed record WorkItemTask(int WorkItemId, TaskInfo Task);

// A piece of a schedule slot. Task is null when no story applies and the slot's fallback should be used.
public sealed record WorkItemSegment(TimeSpan From, TimeSpan To, WorkItemTask? Task);

// Decides which user story was being worked on at any moment, and maps it to the TimeCamp task
// the business automation created for it.
//
// The story being worked on is the most recently activated one that is still active. Stories often stay
// active long after the work ended (waiting for a PR to merge), so an older story is only picked up again
// while it is recent; after that it drops out. When nothing qualifies, the last story worked on is extended.
public sealed class WorkItemTaskResolver
{
    // Time is resolved in steps of this size, so entries start and end on quarter hours.
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(15);

    // How far before the first requested date the history is replayed, so the starting point is right.
    private const int HistoryDays = 60;

    private readonly AzureDevOpsClient _devOps;
    private readonly TimeCampClient _timeCamp;
    private readonly AzureDevOpsOptions _opt;

    private List<Story>? _stories;
    private readonly Dictionary<long, Story?> _resolved = new();
    private long _nextStep;

    // Replay state: the story worked on in the previous step (null if none qualified),
    // and the last story that qualified, with the moment it last did.
    private Story? _current;
    private Story? _last;
    private DateTimeOffset _lastAt;

    public WorkItemTaskResolver(AzureDevOpsClient devOps, TimeCampClient timeCamp, IOptions<AzureDevOpsOptions> opt)
    {
        _devOps = devOps;
        _timeCamp = timeCamp;
        _opt = opt.Value;
    }

    // Splits a schedule slot (local time) into the stories worked on during it.
    // Dates must be requested in ascending order, starting with the earliest one needed.
    public async Task<IReadOnlyList<WorkItemSegment>> ResolveAsync(DateOnly date, TimeSpan from, TimeSpan to, CancellationToken ct = default)
    {
        if (_stories is null)
        {
            var historyStart = ToInstant(date.AddDays(-HistoryDays), TimeSpan.Zero);
            _stories = await LoadStoriesAsync(historyStart, ct);
            _nextStep = historyStart.UtcTicks / Step.Ticks;
        }

        var result = new List<WorkItemSegment>();
        var slotStart = ToInstant(date, from);
        var slotEnd = ToInstant(date, to);
        var cursor = slotStart;

        while (cursor < slotEnd)
        {
            var step = cursor.UtcTicks / Step.Ticks;
            var stepEnd = new DateTimeOffset((step + 1) * Step.Ticks, TimeSpan.Zero);
            var end = stepEnd < slotEnd ? stepEnd : slotEnd;

            var story = StoryAt(step);
            var segFrom = from + (cursor - slotStart);
            var segTo = from + (end - slotStart);

            if (result.Count > 0 && result[^1].Task?.WorkItemId == story?.Id)
                result[^1] = result[^1] with { To = segTo };
            else
                result.Add(new WorkItemSegment(segFrom, segTo, story is null ? null : new WorkItemTask(story.Id, story.Task)));

            cursor = end;
        }

        return result;
    }

    private Story? StoryAt(long step)
    {
        if (_resolved.TryGetValue(step, out var known))
            return known;

        if (step < _nextStep)
            throw new InvalidOperationException("Work item slots must be resolved in ascending date order.");

        var stale = TimeSpan.FromDays(_opt.StaleAfterDays);

        for (; _nextStep <= step; _nextStep++)
        {
            // Sample the middle of the step, so a change is rounded to the nearest step boundary.
            var at = new DateTimeOffset(_nextStep * Step.Ticks, TimeSpan.Zero) + Step / 2;

            // At the very start of the replay there is no history yet, so take the latest active story whatever its age.
            var bootstrap = _last is null;

            var pick = _stories!
                .Select(s => (Story: s, Activated: s.ActivatedAt(at)))
                .Where(x => x.Activated is { } activated &&
                            (bootstrap || x.Story == _current || at - activated <= stale))
                .OrderByDescending(x => x.Activated)
                .ThenByDescending(x => x.Story.Id)
                .Select(x => x.Story)
                .FirstOrDefault();

            if (pick is not null)
            {
                _current = _last = pick;
                _lastAt = at;
                _resolved[_nextStep] = pick;
            }
            else
            {
                // Nothing qualifies: keep extending the last story worked on, for a while.
                _current = null;
                _resolved[_nextStep] = _last is not null && at - _lastAt <= stale ? _last : null;
            }
        }

        return _resolved[step];
    }

    private async Task<List<Story>> LoadStoriesAsync(DateTimeOffset historyStart, CancellationToken ct)
    {
        var me = await _devOps.GetMyIdentityIdAsync(ct);
        var ids = await _devOps.GetCandidateWorkItemIdsAsync(DateOnly.FromDateTime(historyStart.UtcDateTime.AddDays(-1)), ct);
        var tasks = await _timeCamp.ListTasksAsync(ct);
        var paths = TaskPaths.Build(tasks);
        var activeStates = _devOps.ActiveStates;

        var stories = new List<Story>();

        foreach (var id in ids.Order())
        {
            var periods = ActivePeriods(await _devOps.GetRevisionsAsync(id, ct), me, activeStates);
            if (periods.Count == 0)
                continue;

            // Old stories without a usable task could never be picked anyway; only report recent ones.
            var recent = periods.Where(p => p.Start >= historyStart).Select(p => p.Start).ToList();
            var activated = recent.Count > 0 ? $"activated {recent[^1].ToLocalTime():yyyy-MM-dd HH:mm}" : "";

            var matches = FindTasks(tasks, id);
            if (matches.Count == 0)
            {
                if (recent.Count > 0)
                    Console.WriteLine($"WARN\tWork item {id} ({activated}) has no TimeCamp task; ignoring it.");
                continue;
            }

            var inRoot = matches.Where(t => IsUnderRoot(paths[t.Id])).ToList();
            if (inRoot.Count == 0)
            {
                if (recent.Count > 0)
                    Console.WriteLine($"WARN\tWork item {id} ({activated}) has its TimeCamp task outside '{_opt.TimeCampTaskRoot}'; ignoring it ({paths[matches[0].Id]}).");
                continue;
            }

            // The automation sometimes creates the same task twice; pick one deterministically.
            var chosen = inRoot
                .OrderBy(t => t.Archived)
                .ThenBy(t => long.TryParse(t.Id, out var n) ? n : long.MaxValue)
                .First();

            if (inRoot.Count > 1 && recent.Count > 0)
            {
                Console.WriteLine(
                    $"WARN\tWork item {id} has {inRoot.Count} TimeCamp tasks ({string.Join(", ", inRoot.Select(t => t.Id))}); using {chosen.Id}.");
            }

            stories.Add(new Story(id, chosen, periods));
        }

        return stories;
    }

    // Periods during which the story was in an active state and assigned to `me`.
    private static List<Period> ActivePeriods(IReadOnlyList<WorkItemRevision> revisions, string me, IReadOnlyList<string> activeStates)
    {
        var periods = new List<Period>();
        DateTimeOffset? start = null;

        foreach (var rev in revisions)
        {
            var active = activeStates.Contains(rev.State, StringComparer.OrdinalIgnoreCase) &&
                         string.Equals(rev.AssignedToId, me, StringComparison.OrdinalIgnoreCase);

            if (active && start is null)
            {
                start = rev.ChangedAt;
            }
            else if (!active && start is not null)
            {
                periods.Add(new Period(start.Value, rev.ChangedAt));
                start = null;
            }
        }

        // Still active: the current state also applies to the future.
        if (start is not null)
            periods.Add(new Period(start.Value, DateTimeOffset.MaxValue));

        return periods;
    }

    private static DateTimeOffset ToInstant(DateOnly date, TimeSpan timeOfDay)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified) + timeOfDay;
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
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

    private sealed record Period(DateTimeOffset Start, DateTimeOffset End);

    private sealed record Story(int Id, TaskInfo Task, List<Period> Periods)
    {
        // When the active period containing `at` began, or null if the story was not active then.
        public DateTimeOffset? ActivatedAt(DateTimeOffset at)
        {
            foreach (var p in Periods)
            {
                if (p.Start <= at && at < p.End)
                    return p.Start;
            }

            return null;
        }
    }
}
