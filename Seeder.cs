using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

public sealed class Seeder
{
    // Seed keys of WorkItem slots look like "<yyyyMMdd>|wi|task=...|HH:mm-HH:mm".
    private const string WorkItemSeedTag = "wi";
    private static readonly Regex WorkItemDayKey = new($@"^(\d{{8}}){WorkItemSeedTag}task=", RegexOptions.IgnoreCase);

    private readonly TimeCampClient _client;
    private readonly TimeCampOptions _opt;
    private readonly Dictionary<string, List<ScheduleItem>> _schedule;
    private readonly WorkItemTaskResolver _workItems;
    private readonly ArgentinaHolidayCalendar _holidays;
    private readonly TimeProvider _clock;

    public Seeder(
        TimeCampClient client,
        IOptions<TimeCampOptions> opt,
        IOptions<Dictionary<string, List<ScheduleItem>>> schedule,
        WorkItemTaskResolver workItems,
        ArgentinaHolidayCalendar holidays,
        TimeProvider? clock = null)
    {
        _client = client;
        _opt = opt.Value;
        _schedule = schedule.Value;
        _workItems = workItems;
        _holidays = holidays;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<int> PrintTasksAsync(CancellationToken ct = default)
    {
        // basic connectivity check
        _ = await _client.GetMeAsync(ct);

        var tasks = await _client.ListTasksAsync(ct);

        var paths = TaskPaths.Build(tasks);

        foreach (var t in tasks.OrderBy(t => paths[t.Id], StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"{t.Id}\t{paths[t.Id]}");

        return 0;
    }

    public async Task<int> SeedAsync(string[] args, CancellationToken ct = default)
    {
        var (first, last, dryRun, skipWeeks, skipDays, weekStart, catchUpFile) = ParseArgs(args);
        if (catchUpFile is null)
            return await SeedRangeAsync(first, last, dryRun, skipWeeks, skipDays, weekStart, ct);

        // A persistent systemd timer fires only once after missing multiple Mondays.
        var saved = await File.ReadAllTextAsync(catchUpFile, ct);
        var next = DateOnly.ParseExact(saved.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (next.DayOfWeek != weekStart)
            throw new InvalidDataException($"Expected a {weekStart} in {catchUpFile}.");

        while (next <= first)
        {
            var result = await SeedRangeAsync(next, next.AddDays(6), dryRun, skipWeeks, skipDays, weekStart, ct);
            if (result != 0) return result;

            next = next.AddDays(7);
            if (dryRun) continue;

            // Replace only after the whole week succeeds. An interrupted run retries that week.
            var temp = catchUpFile + ".tmp";
            await File.WriteAllTextAsync(temp, next.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\n", ct);
            File.Move(temp, catchUpFile, overwrite: true);
        }

        Console.WriteLine($"{(dryRun ? "Preview through" : "Caught up through")} {last:yyyy-MM-dd}.");
        return 0;
    }

    private async Task<int> SeedRangeAsync(DateOnly first, DateOnly last, bool dryRun,
        HashSet<int> skipWeeks, HashSet<int> skipDays, DayOfWeek weekStart, CancellationToken ct)
    {
        Console.WriteLine($"Seeding {first:yyyy-MM-dd} through {last:yyyy-MM-dd}{(dryRun ? " (dry run)" : "")}");

        var excludedDates = new HashSet<DateOnly>(_opt.SkipDates);
        if (_opt.SkipArgentinaImmovableHolidays)
        {
            for (var year = first.Year; year <= last.Year; year++)
            {
                var holidays = await _holidays.GetImmovableAsync(year, ct);
                foreach (var (date, name) in holidays.OrderBy(h => h.Key))
                {
                    if (date < first || date > last) continue;
                    excludedDates.Add(date);
                    Console.WriteLine($"HOLIDAY\t{date:yyyy-MM-dd}\tFeriado inamovible: {name}");
                }
            }
        }

        // connectivity check early
        _ = await _client.GetMeAsync(ct);

        // optional name->id map if any item uses Task (not TaskId)
        var needTaskLookup = _schedule.Values.SelectMany(x => x).Any(i => string.IsNullOrWhiteSpace(i.TaskId) && !string.IsNullOrWhiteSpace(i.Task));
        var taskPathToId = needTaskLookup
            ? await BuildTaskPathToIdAsync(ct)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var planned = await BuildPlanAsync(first, last, taskPathToId, skipWeeks, skipDays, excludedDates, weekStart, ct);

        if (planned.Count == 0)
        {
            Console.WriteLine("No planned entries for this date range based on your weekday configuration and skip options.");
            return 0;
        }

        var from = planned.Min(p => p.Date);
        var to = planned.Max(p => p.Date);

        var existing = await _client.ListTimeEntriesAsync(from, to, ct);
        // TimeCamp strips '|' from descriptions, so keys are compared without it.
        var existingKeys = new HashSet<string>(
            existing.SelectMany(e => ExtractSeedKeys(e.Note)).Select(NormalizeSeedKey),
            StringComparer.OrdinalIgnoreCase);

        // WorkItem slots are seeded per day as a whole: how they split depends on which stories were active,
        // which can change between runs, so their exact keys are not stable.
        var seededWorkItemDays = existingKeys
            .Select(k => WorkItemDayKey.Match(k))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        bool AlreadySeeded(PlannedEntry p) =>
            existingKeys.Contains(NormalizeSeedKey(p.SeedKey)) ||
            (p.IsWorkItemSlot && seededWorkItemDays.Contains($"{p.Date:yyyyMMdd}"));

        var toCreate = planned.Where(p => !AlreadySeeded(p)).ToList();
        var toSkip = planned.Count - toCreate.Count;

        Console.WriteLine($"Planned: {planned.Count}, Skip(existing): {toSkip}, Create: {toCreate.Count}, Range: {from:yyyy-MM-dd}..{to:yyyy-MM-dd}");

        foreach (var p in planned.OrderBy(p => p.Date).ThenBy(p => p.From))
        {
            var action = AlreadySeeded(p) ? "SKIP" : (dryRun ? "DRY" : "CREATE");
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

    private (DateOnly first, DateOnly last, bool dryRun, HashSet<int> skipWeeks, HashSet<int> skipDays, DayOfWeek weekStart, string? catchUpFile) ParseArgs(string[] args)
    {
        int? year = null, month = null;
        bool dry = false;
        bool previousWeek = false;
        string? catchUpFile = null;

        var skipWeeks = new HashSet<int>();
        var skipDays = new HashSet<int>();
        var weekStart = DayOfWeek.Monday;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];

            if (a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)) { dry = true; continue; }
            if (a.Equals("--previous-week", StringComparison.OrdinalIgnoreCase)) { previousWeek = true; continue; }

            if (a.Equals("--catch-up-file", StringComparison.OrdinalIgnoreCase))
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("--catch-up-file requires a path.");
                catchUpFile = args[i];
                continue;
            }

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

            if (a.Equals("--skip-days", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                foreach (var d in ParseDayList(args[++i]))
                    skipDays.Add(d);
                continue;
            }

            if (a.Equals("--week-start", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                weekStart = ParseDayOfWeek(args[++i]);
                continue;
            }
        }

        if (previousWeek)
        {
            if (year.HasValue || month.HasValue || skipDays.Count > 0 || skipWeeks.Count > 0)
                throw new ArgumentException("--previous-week cannot be combined with monthly date or skip arguments.");

            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            var daysSinceWeekStart = (7 + (int)today.DayOfWeek - (int)weekStart) % 7;
            var start = today.AddDays(-daysSinceWeekStart - 7);
            return (start, start.AddDays(6), dry, skipWeeks, skipDays, weekStart, catchUpFile);
        }

        if (catchUpFile is not null)
            throw new ArgumentException("--catch-up-file requires --previous-week.");

        if (year is null || month is null)
            throw new ArgumentException("Use --previous-week or --year YYYY --month M (1-12).");

        if (month < 1 || month > 12) throw new ArgumentOutOfRangeException(nameof(month));

        ValidateSkipDays(skipDays, year.Value, month.Value);

        var first = new DateOnly(year.Value, month.Value, 1);
        var last = new DateOnly(year.Value, month.Value, DateTime.DaysInMonth(year.Value, month.Value));
        return (first, last, dry, skipWeeks, skipDays, weekStart, null);
    }
    
    private static IEnumerable<int> ParseWeekList(string text)
    {
        // accepts: "2,3" or "2-4" or "2,4-5"
        return ParsePositiveNumberList(text, "Week");
    }

    private static IEnumerable<int> ParseDayList(string text)
    {
        // accepts: "1,25" or "1-3" or "1,24-25"
        return ParsePositiveNumberList(text, "Day");
    }

    private static IEnumerable<int> ParsePositiveNumberList(string text, string itemName)
    {
        foreach (var part in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', StringComparison.Ordinal);
            if (dash > 0)
            {
                var a = int.Parse(part[..dash], CultureInfo.InvariantCulture);
                var b = int.Parse(part[(dash + 1)..], CultureInfo.InvariantCulture);
                if (a <= 0 || b <= 0) throw new ArgumentOutOfRangeException(nameof(text), $"{itemName} numbers must be >= 1.");
                if (b < a) (a, b) = (b, a);
                for (var w = a; w <= b; w++) yield return w;
            }
            else
            {
                var w = int.Parse(part, CultureInfo.InvariantCulture);
                if (w <= 0) throw new ArgumentOutOfRangeException(nameof(text), $"{itemName} numbers must be >= 1.");
                yield return w;
            }
        }
    }

    private static void ValidateSkipDays(IEnumerable<int> skipDays, int year, int month)
    {
        var daysInMonth = DateTime.DaysInMonth(year, month);
        foreach (var day in skipDays)
        {
            if (day > daysInMonth)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(skipDays),
                    $"Invalid --skip-days value {day} for {year:0000}-{month:00}. Month has {daysInMonth} days.");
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

    private async Task<List<PlannedEntry>> BuildPlanAsync(
        DateOnly first,
        DateOnly last,
        Dictionary<string, string> taskPathToId,
        HashSet<int> skipWeeks,
        HashSet<int> skipDays,
        HashSet<DateOnly> excludedDates,
        DayOfWeek weekStart,
        CancellationToken ct)
    {
        var result = new List<PlannedEntry>();

        for (var date = first; date <= last; date = date.AddDays(1))
        {
            if (skipDays.Contains(date.Day) || excludedDates.Contains(date))
                continue;
            
            var wom = GetWeekOfMonth(date, weekStart);
            if (skipWeeks.Contains(wom))
                continue;
            
            var weekdayName = date.DayOfWeek.ToString();
            var lastWeekdayName = $"Last{weekdayName}";
            var scheduleName = IsLastWeekdayOccurrenceInMonth(date) && _schedule.ContainsKey(lastWeekdayName)
                ? lastWeekdayName
                : weekdayName;

            if (!_schedule.TryGetValue(scheduleName, out var items) || items.Count == 0)
                continue;

            var dayEntries = new List<PlannedEntry>(items.Count);
            var workItemSlots = new List<Slot>();

            foreach (var item in items)
            {
                // Parse once, use TimeSpan for logic.
                var fromTs = ParseHHmm(item.From);
                var toTs   = ParseHHmm(item.To);

                if (toTs <= fromTs)
                    throw new InvalidOperationException(
                        $"Invalid interval {item.From}-{item.To} in {scheduleName}. 'To' must be after 'From' (no midnight-crossing supported).");

                if (item.IsWorkItemSlot)
                {
                    workItemSlots.Add(new Slot(fromTs, toTs, item));
                    continue;
                }

                var taskId = ResolveTaskId(item, taskPathToId);
                var human = item.Note ?? item.Task ?? $"Task {taskId}";

                dayEntries.Add(CreateEntry(date, fromTs, toTs, taskId, human, isWorkItemSlot: false));
            }

            if (workItemSlots.Count > 0)
                dayEntries.AddRange(await PlanWorkItemSlotsAsync(date, scheduleName, workItemSlots, ct));
            
            var dups = dayEntries
                .GroupBy(e => (e.From, e.To, e.TaskId))
                .Where(g => g.Count() > 1)
                .ToArray();

            if (dups.Length > 0)
            {
                var dup = dups[0];
                throw new InvalidOperationException(
                    $"Duplicate entries in {scheduleName} ({date:yyyy-MM-dd}): {dup.Key.From}-{dup.Key.To} task={dup.Key.TaskId} appears {dup.Count()} times.");
            }
            
            ValidateNoOverlaps(scheduleName, date, dayEntries);
            result.AddRange(dayEntries);
        }

        return result;

        static TimeSpan ParseHHmm(string s)
        {
            // strict HH:mm
            return TimeSpan.ParseExact(s, @"hh\:mm", CultureInfo.InvariantCulture);
        }
    }

    private async Task<List<PlannedEntry>> PlanWorkItemSlotsAsync(
        DateOnly date,
        string scheduleName,
        List<Slot> slots,
        CancellationToken ct)
    {
        var result = new List<PlannedEntry>();

        foreach (var slot in slots.OrderBy(s => s.From))
        {
            foreach (var segment in await _workItems.ResolveAsync(date, slot.From, slot.To, ct))
            {
                if (segment.Task is { } story)
                {
                    result.Add(CreateEntry(date, segment.From, segment.To, story.Task.Id, story.Task.Name, isWorkItemSlot: true));
                    continue;
                }

                var fallback = slot.Item.FallbackTaskId?.Trim();
                if (string.IsNullOrWhiteSpace(fallback))
                {
                    Console.WriteLine($"WARN\t{date:yyyy-MM-dd}\tNo work item and no FallbackTaskId for {scheduleName} {slot.Item.From}-{slot.Item.To}; leaving it empty.");
                    continue;
                }

                result.Add(CreateEntry(date, segment.From, segment.To, fallback, slot.Item.Note ?? $"Task {fallback}", isWorkItemSlot: true));
            }
        }

        return result;
    }

    private static PlannedEntry CreateEntry(DateOnly date, TimeSpan fromTs, TimeSpan toTs, string taskId, string humanNote, bool isWorkItemSlot)
    {
        // Keep strings only for payload/keys/logs.
        var from = fromTs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        var to   = toTs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

        var seedKey = isWorkItemSlot
            ? $"{date:yyyyMMdd}|{WorkItemSeedTag}|task={taskId}|{from}-{to}"
            : $"{date:yyyyMMdd}|task={taskId}|{from}-{to}";

        return new PlannedEntry(date, from, to, taskId, (int)(toTs - fromTs).TotalSeconds, seedKey, humanNote, isWorkItemSlot);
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
        var paths = TaskPaths.Build(tasks);

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tasks)
        {
            var path = paths[t.Id];
            // last write wins; if you have duplicates, that's exactly why this is brittle.
            dict[path] = t.Id;
        }

        return dict;
    }

    private static string NormalizeSeedKey(string key) => key.Replace("|", "", StringComparison.Ordinal);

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
    
    private static void ValidateNoOverlaps(string scheduleName, DateOnly date, IReadOnlyList<PlannedEntry> entries)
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
                    $"Overlap in {scheduleName} ({date:yyyy-MM-dd}): {ordered[i - 1].Entry.From}-{ordered[i - 1].Entry.To} overlaps {ordered[i].Entry.From}-{ordered[i].Entry.To}");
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

    private static bool IsLastWeekdayOccurrenceInMonth(DateOnly date)
    {
        return date.AddDays(7).Month != date.Month;
    }

    private sealed record PlannedEntry(
        DateOnly Date,
        string From,
        string To,
        string TaskId,
        int DurationSeconds,
        string SeedKey,
        string HumanNote,
        bool IsWorkItemSlot
    );

    private sealed record Slot(TimeSpan From, TimeSpan To, ScheduleItem Item);
}
