using System.Globalization;
using Microsoft.Extensions.Options;

public sealed class Seeder
{
    private readonly TimeCampClient _client;
    private readonly TimeCampOptions _opt;
    private readonly Dictionary<string, List<ScheduleItem>> _schedule;

    public Seeder(
        TimeCampClient client,
        IOptions<TimeCampOptions> opt,
        IOptions<Dictionary<string, List<ScheduleItem>>> schedule)
    {
        _client = client;
        _opt = opt.Value;
        _schedule = schedule.Value;
    }

    public async Task<int> PrintTasksAsync(CancellationToken ct = default)
    {
        // basic connectivity check
        _ = await _client.GetMeAsync(ct);

        var tasks = await _client.ListTasksAsync(ct);

        // build path strings
        var byId = tasks.ToDictionary(t => t.Id, t => t);
        string PathOf(TaskInfo t)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var parts = new List<string> { t.Name };
            var cur = t;

            while (!string.IsNullOrWhiteSpace(cur.ParentId) && byId.TryGetValue(cur.ParentId!, out var p))
            {
                if (!seen.Add(p.Id)) break; // cycle guard
                parts.Add(p.Name);
                cur = p;
            }

            parts.Reverse();
            return string.Join(" / ", parts);
        }

        foreach (var t in tasks.OrderBy(t => PathOf(t), StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"{t.Id}\t{PathOf(t)}");

        return 0;
    }

    public async Task<int> SeedAsync(string[] args, CancellationToken ct = default)
    {
        var (year, month, dryRun, skipWeeks, weekStart) = ParseArgs(args);

        // connectivity check early
        _ = await _client.GetMeAsync(ct);

        // optional name->id map if any item uses Task (not TaskId)
        var needTaskLookup = _schedule.Values.SelectMany(x => x).Any(i => string.IsNullOrWhiteSpace(i.TaskId) && !string.IsNullOrWhiteSpace(i.Task));
        var taskPathToId = needTaskLookup
            ? await BuildTaskPathToIdAsync(ct)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var planned = BuildPlan(year, month, taskPathToId, skipWeeks, weekStart);

        if (planned.Count == 0)
        {
            Console.WriteLine("No planned entries for this month based on your weekday configuration.");
            return 0;
        }

        var from = planned.Min(p => p.Date);
        var to = planned.Max(p => p.Date);

        var existing = await _client.ListTimeEntriesAsync(from, to, ct);
        var existingKeys = new HashSet<string>(
            existing.SelectMany(e => ExtractSeedKeys(e.Note)),
            StringComparer.OrdinalIgnoreCase);

        var toCreate = planned.Where(p => !existingKeys.Contains(p.SeedKey)).ToList();
        var toSkip = planned.Count - toCreate.Count;

        Console.WriteLine($"Planned: {planned.Count}, Skip(existing): {toSkip}, Create: {toCreate.Count}, Range: {from:yyyy-MM-dd}..{to:yyyy-MM-dd}");

        foreach (var p in planned.OrderBy(p => p.Date).ThenBy(p => p.From))
        {
            var action = existingKeys.Contains(p.SeedKey) ? "SKIP" : (dryRun ? "DRY" : "CREATE");
            Console.WriteLine($"{action}\t{p.Date:yyyy-MM-dd}\t{p.From}-{p.To}\tTask:{p.TaskId}\t{p.HumanNote}");
        }

        if (dryRun)
            return 0;

        // Create sequentially to reduce rate-limit pain.
        foreach (var p in toCreate)
        {
            var payload = new CreateTimeEntryRequest(
                date: p.Date.ToString("yyyy-MM-dd"),
                start: $"{p.Date:yyyy-MM-dd} {p.From}:00",
                end: $"{p.Date:yyyy-MM-dd} {p.To}:00",
                duration: p.DurationSeconds,
                note: $"{p.HumanNote} {_opt.SeedNotePrefix}:{p.SeedKey}",
                task_id: p.TaskId
            );

            var resp = await _client.CreateTimeEntryAsync(payload, ct);

            // Pipedream shows a common response field: entry_id
            // We'll print whatever we can.
            var entryId = resp.ValueKind == System.Text.Json.JsonValueKind.Object &&
                          resp.TryGetProperty("entry_id", out var idEl)
                ? idEl.ToString()
                : "(unknown id)";

            Console.WriteLine($"CREATED\t{p.Date:yyyy-MM-dd}\t{p.From}-{p.To}\tTask:{p.TaskId}\tEntryId:{entryId}");
        }

        return 0;
    }

    private static (int year, int month, bool dryRun, HashSet<int> skipWeeks, DayOfWeek weekStart) ParseArgs(string[] args)
    {
        int? year = null, month = null;
        bool dry = false;

        var skipWeeks = new HashSet<int>();
        var weekStart = DayOfWeek.Monday;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];

            if (a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) { dry = true; continue; }

            if (a.Equals("--year", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                year = int.Parse(args[++i], CultureInfo.InvariantCulture);
                continue;
            }

            if (a.Equals("--month", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                month = int.Parse(args[++i], CultureInfo.InvariantCulture);
                continue;
            }

            if (a.Equals("--skip-weeks", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                foreach (var w in ParseWeekList(args[++i]))
                    skipWeeks.Add(w);
                continue;
            }

            if (a.Equals("--week-start", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                weekStart = ParseDayOfWeek(args[++i]);
                continue;
            }
        }

        if (year is null || month is null)
            throw new ArgumentException("Missing required args: --year YYYY --month M (1-12). Optional: --dry-run --skip-weeks 2,3 --week-start Monday");

        if (month < 1 || month > 12) throw new ArgumentOutOfRangeException(nameof(month));

        return (year.Value, month.Value, dry, skipWeeks, weekStart);
    }
    
    private static IEnumerable<int> ParseWeekList(string text)
    {
        // accepts: "2,3" or "2-4" or "2,4-5"
        foreach (var part in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            if (dash > 0)
            {
                var a = int.Parse(part[..dash], CultureInfo.InvariantCulture);
                var b = int.Parse(part[(dash + 1)..], CultureInfo.InvariantCulture);
                if (a <= 0 || b <= 0) throw new ArgumentOutOfRangeException(nameof(text), "Week numbers must be >= 1.");
                if (b < a) (a, b) = (b, a);
                for (var w = a; w <= b; w++) yield return w;
            }
            else
            {
                var w = int.Parse(part, CultureInfo.InvariantCulture);
                if (w <= 0) throw new ArgumentOutOfRangeException(nameof(text), "Week numbers must be >= 1.");
                yield return w;
            }
        }
    }

    private static DayOfWeek ParseDayOfWeek(string text)
    {
        // supports "Mon", "Monday", etc.
        if (Enum.TryParse<DayOfWeek>(text, ignoreCase: true, out var d))
            return d;

        // common short forms
        return text.Trim().ToLowerInvariant() switch
        {
            "mon" => DayOfWeek.Monday,
            "tue" => DayOfWeek.Tuesday,
            "wed" => DayOfWeek.Wednesday,
            "thu" => DayOfWeek.Thursday,
            "fri" => DayOfWeek.Friday,
            "sat" => DayOfWeek.Saturday,
            "sun" => DayOfWeek.Sunday,
            _ => throw new ArgumentException($"Invalid --week-start '{text}'. Use Monday..Sunday.")
        };
    }

    private List<PlannedEntry> BuildPlan(
        int year,
        int month,
        Dictionary<string, string> taskPathToId,
        HashSet<int> skipWeeks,
        DayOfWeek weekStart)
    {
        var first = new DateOnly(year, month, 1);
        var daysInMonth = DateTime.DaysInMonth(year, month);

        var result = new List<PlannedEntry>();

        for (var d = 0; d < daysInMonth; d++)
        {
            var date = first.AddDays(d);
            
            var wom = GetWeekOfMonth(date, weekStart);
            if (skipWeeks.Contains(wom))
                continue;
            
            var weekdayName = date.DayOfWeek.ToString();

            if (!_schedule.TryGetValue(weekdayName, out var items) || items.Count == 0)
                continue;

            var dayEntries = new List<PlannedEntry>(items.Count);

            foreach (var item in items)
            {
                var taskId = ResolveTaskId(item, taskPathToId);

                // Parse once, use TimeSpan for logic.
                var fromTs = ParseHHmm(item.From);
                var toTs   = ParseHHmm(item.To);

                if (toTs <= fromTs)
                    throw new InvalidOperationException(
                        $"Invalid interval {item.From}-{item.To} on {weekdayName}. 'To' must be after 'From' (no midnight-crossing supported).");

                var durationSeconds = (int)(toTs - fromTs).TotalSeconds;

                // Keep strings only for payload/keys/logs.
                var from = fromTs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
                var to   = toTs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

                var seedKey = $"{date:yyyyMMdd}|task={taskId}|{from}-{to}";
                var human = item.Note ?? item.Task ?? $"Task {taskId}";

                dayEntries.Add(new PlannedEntry(date, from, to, taskId, durationSeconds, seedKey, human));
            }
            
            var dups = dayEntries
                .GroupBy(e => (e.From, e.To, e.TaskId))
                .Where(g => g.Count() > 1)
                .ToArray();

            if (dups.Length > 0)
            {
                var dup = dups[0];
                throw new InvalidOperationException(
                    $"Duplicate entries on {weekdayName} ({date:yyyy-MM-dd}): {dup.Key.From}-{dup.Key.To} task={dup.Key.TaskId} appears {dup.Count()} times.");
            }
            
            ValidateNoOverlaps(weekdayName, date, dayEntries);
            result.AddRange(dayEntries);
        }

        return result;

        static TimeSpan ParseHHmm(string s)
        {
            // strict HH:mm
            return TimeSpan.ParseExact(s, @"hh\:mm", CultureInfo.InvariantCulture);
        }
    }

    private string ResolveTaskId(ScheduleItem item, Dictionary<string, string> taskPathToId)
    {
        if (!string.IsNullOrWhiteSpace(item.TaskId))
            return item.TaskId.Trim();

        if (!string.IsNullOrWhiteSpace(item.Task))
        {
            var key = item.Task.Trim();
            if (taskPathToId.TryGetValue(key, out var id))
                return id;

            throw new InvalidOperationException($"Task path not found: '{item.Task}'. Run `tasks` and copy the TaskId instead.");
        }

        throw new InvalidOperationException("Each schedule item must have TaskId (recommended) or Task (full path).");
    }

    private async Task<Dictionary<string, string>> BuildTaskPathToIdAsync(CancellationToken ct)
    {
        var tasks = await _client.ListTasksAsync(ct);
        var byId = tasks.ToDictionary(t => t.Id, t => t);

        string PathOf(TaskInfo t)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var parts = new List<string> { t.Name };
            var cur = t;

            while (!string.IsNullOrWhiteSpace(cur.ParentId) && byId.TryGetValue(cur.ParentId!, out var p))
            {
                if (!seen.Add(p.Id)) break;
                parts.Add(p.Name);
                cur = p;
            }

            parts.Reverse();
            return string.Join(" / ", parts);
        }

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tasks)
        {
            var path = PathOf(t);
            // last write wins; if you have duplicates, that's exactly why this is brittle.
            dict[path] = t.Id;
        }

        return dict;
    }

    private IEnumerable<string> ExtractSeedKeys(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) yield break;

        // expects "... [tc-seed]:<seedKey>"
        var marker = _opt.SeedNotePrefix + ":";
        var idx = note.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) yield break;

        var key = note[(idx + marker.Length)..].Trim();
        if (!string.IsNullOrWhiteSpace(key))
            yield return key;
    }
    
    private static void ValidateNoOverlaps(string weekdayName, DateOnly date, IReadOnlyList<PlannedEntry> entries)
    {
        var ordered = entries
            .Select(e => new
            {
                Entry = e,
                From = TimeSpan.ParseExact(e.From, @"hh\:mm", CultureInfo.InvariantCulture),
                To   = TimeSpan.ParseExact(e.To,   @"hh\:mm", CultureInfo.InvariantCulture),
            })
            .OrderBy(x => x.From)
            .ToArray();

        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].From < ordered[i - 1].To)
            {
                throw new InvalidOperationException(
                    $"Overlap on {weekdayName} ({date:yyyy-MM-dd}): {ordered[i - 1].Entry.From}-{ordered[i - 1].Entry.To} overlaps {ordered[i].Entry.From}-{ordered[i].Entry.To}");
            }
        }
    }
    
    private static int GetWeekOfMonth(DateOnly date, DayOfWeek weekStart)
    {
        var first = new DateOnly(date.Year, date.Month, 1);

        // Move back to the weekStart of the calendar row containing the 1st.
        var diff = (7 + (int)first.DayOfWeek - (int)weekStart) % 7;
        var firstWeekStart = first.AddDays(-diff);

        // DateOnly.DayNumber is an absolute day index.
        return ((date.DayNumber - firstWeekStart.DayNumber) / 7) + 1;
    }

    private sealed record PlannedEntry(
        DateOnly Date,
        string From,
        string To,
        string TaskId,
        int DurationSeconds,
        string SeedKey,
        string HumanNote
    );
}