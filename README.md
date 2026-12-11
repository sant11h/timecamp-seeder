# TimeCampSeeder

Small .NET console app to **seed TimeCamp timesheet entries** from a hardcoded weekly schedule stored in `appsettings.json`.

- Uses TimeCamp **Third‑Party API** (`/third_party/api`) with a personal API token.
- Designed to be **idempotent**: created entries include a deterministic marker in the note (`SeedNotePrefix`) so re-running will skip already-seeded entries.
- Includes a **dry-run** mode so you can preview what would be created.

---

## Requirements

- .NET SDK (the project targets the `TargetFramework` specified in `TimeCampSeeder.csproj`)
- A TimeCamp API token

---

## Configuration

Create/edit `appsettings.json`:

```json
{
  "TimeCamp": {
    "BaseUrl": "https://app.timecamp.com/third_party/api/",
    "Token": "PUT_YOUR_TOKEN_HERE",
    "TasksEndpoint": "tasks",
    "TimeEntriesEndpoint": "entries",
    "SkipArgentinaImmovableHolidays": true,
    "SkipDates": [],
    "SeedNotePrefix": "[tc-seed]"
  },

  "TimeCampTasksConfiguration": {
    "Monday": [
      { "From": "08:00", "To": "09:00", "TaskId": "70681701", "Note": "Project / Dev" },
      { "From": "09:00", "To": "10:00", "TaskId": "70733409", "Note": "Project / PM" }
    ],
    "Tuesday": [
      { "From": "08:00", "To": "09:00", "TaskId": "70681701", "Note": "Project / Dev" }
    ],
    "Friday": [
      { "From": "08:00", "To": "13:00", "TaskId": "70681701", "Note": "Project / Dev" }
    ],
    "LastFriday": [
      { "From": "07:00", "To": "13:00", "TaskId": "70681701", "Note": "Project / Dev" }
    ]
  }
}
```

### Notes

- Prefer `TaskId`. Task names/paths are not stable and may not be unique.
- Times must be **strict `HH:mm`** (24h clock).
- Intervals must be **non-overlapping** per day (adjacent boundaries like `08:00-09:00` then `09:00-10:00` are allowed).
- Midnight-crossing entries (e.g. `22:00` → `02:00`) are **not supported**.
- To replace a weekday schedule only on its final occurrence in a month, add a `Last<Weekday>` key such as `LastFriday`. The override replaces the regular schedule for that date; it is not merged with it. `LastMonday` through `LastSunday` are also supported.

---

## Argentina national holidays

The supplied configuration enables `TimeCamp:SkipArgentinaImmovableHolidays`. Each `seed` run reads the [official Argentine calendar](https://www.argentina.gob.ar/feriados) for the requested year and prints a `HOLIDAY` line for each excluded date in the month. This also works with `--dry-run`.

Only national dates marked **inamovible** are skipped, including both days of Carnaval and Viernes Santo. Trasladables, tourist bridge days, local holidays and días no laborables follow the normal schedule. A date with multiple classifications is skipped if any national entry is inamovible.

The filter applies to every slot, including Azure DevOps work items and last-weekday overrides. You can still use `--skip-days` and `--skip-weeks` for additional time off. Existing TimeCamp entries stay untouched. Set the option to `false` or omit it to disable the calendar lookup.

If the government returns HTTP 404 for a year from 2018 onward, the seeder warns and calculates the recurring holidays under [Ley 27.399, article 1](https://www.argentina.gob.ar/normativa/nacional/ley-27399-281835/texto). This fallback can miss one-off holidays. Use `--skip-days` for any such dates. Other download errors stop the run before it creates entries.

---

## Azure DevOps work items

The business automation creates a TimeCamp task for each Azure DevOps user story, and the task name contains the story ID.
A schedule slot can use those tasks instead of a fixed `TaskId`:

```json
{ "From": "10:00", "To": "13:00", "Source": "WorkItem", "FallbackTaskId": "70681701", "Note": "Project / Dev" }
```

The seeder reads each story's history from Azure DevOps and, for every moment of a `WorkItem` slot, picks the story you were working on:

1. A story counts as active while it is **assigned to you** and in an `ActiveStates` state. The exact times of those changes are used, rounded to 15 minutes.
2. The story being worked on is the **most recently activated** one that is still active.
3. When that story is resolved or closed, the seeder goes back to the previous story that is still active, but only if it was activated less than `StaleAfterDays` days ago.
   Stories that stay active for a long time while you work on other things (for example, waiting for a PR to merge) therefore drop out.
4. If no story qualifies, the last story worked on is extended, for at most `StaleAfterDays` days. After that, `FallbackTaskId` (with `Note`) is used.
5. Dates in the future use the current state.

Each story's TimeCamp task is found through its `external_task_id` (`ado-<project-guid>-<storyId>`). If a task has no external ID, the seeder falls back to a name starting with `<storyId> - `.
Recently activated stories with no task, or whose task is outside `TimeCampTaskRoot`, are skipped with a `WARN`.
If the automation created duplicate tasks, archived ones are skipped and the lowest remaining ID is used.

Slots that use a fixed `TaskId` (e.g. Agile PM) behave as before.

### Configuration

```json
"AzureDevOps": {
  "OrganizationUrl": "https://dev.azure.com/your-org",
  "Project": "Your Project",
  "Pat": "",
  "WorkItemType": "User Story",
  "ActiveStates": [ "Active" ],
  "StaleAfterDays": 7,
  "TimeCampTaskRoot": "ITsynch / Suite 3.0"
}
```

The PAT needs the **Work Items (Read)** scope. Keep it out of `appsettings.json`:

```bash
dotnet user-secrets --project TimeCampSeederApp.csproj set "AzureDevOps:Pat" "<your PAT>"
# or: export AzureDevOps__Pat=<your PAT>
```

The same works for `TimeCamp:Token`.

---

## Commands

The CLI supports two commands:

- `tasks` — list tasks (IDs + full paths)
- `seed`  — seed a month or the previous week based on weekday configuration

When running via `dotnet run`, pass arguments after `--`.

### `tasks`

Lists tasks so you can copy task IDs into `appsettings.json`.

```bash
dotnet run -- tasks
```

Output format:

```
<TaskId>    <Full Task Path>
```

Example:

```
70681701    ITsynch / Suite 3.0 / Development
70733409    ITsynch / Suite 3.0 / Agile Project Management
```

---

### `seed`

Choose a calendar month with `--year YYYY --month M`, or use `--previous-week` for the last completed calendar week in local time. The latter defaults to Monday through Sunday and works across month and year boundaries. Use `--week-start` to change the first weekday.

```bash
dotnet run -- seed --previous-week --dry-run
```

**Optional arguments**

- `--dry-run`  
  Prints what would be created, but does not POST entries.  
  (Still reads existing entries to compute idempotency / skip count.)

- `--skip-weeks <list>` (monthly runs only)
  Skips seeding for the given **week-of-month indices**.  
  Accepts comma-separated values and ranges:
  - `2,3`
  - `2-4`
  - `2,4-5`

  Week-of-month is computed as the **calendar row** containing the 1st, with weeks starting on `--week-start` (default Monday).

- `--skip-days <list>` (monthly runs only)
  Skips seeding for the given **day-of-month numbers**.
  Accepts comma-separated values and ranges:
  - `1,25`
  - `1-3`
  - `1,24-25`

- `--week-start <day>`  
  Controls how week boundaries are computed for `--skip-weeks`.  
  Values: `Monday`..`Sunday` (also accepts `Mon`, `Tue`, etc).  
  Default: `Monday`.

---

## Schedule weekly runs on Linux

The systemd user timer runs every Monday at 09:00 in Buenos Aires. It processes completed weeks from Monday through Sunday, applies the configured holiday filter, and skips entries already marked by the seeder.

For vacations or other days off, set `SkipDates` in the `TimeCamp` section of `appsettings.json`, for example `"SkipDates": ["2026-12-21", "2026-12-22"]`. This applies to scheduled and manual runs. Pausing the timer only delays processing. Manual exclusions from earlier monthly commands do not carry over.

From the repository root, choose one installation mode.

```bash
./scripts/install-weekly-timer.sh         # Schedule previews only
./scripts/install-weekly-timer.sh --live  # Schedule actual TimeCamp writes
```

The installer publishes a Release build and enables the timer for your user. Rerun it in the desired mode after code changes. The service reads the repository's current `appsettings.json` and your .NET user secrets each time. Keep the checkout in place.

If the computer is asleep, the timer runs after resume. If it is off, the timer runs when your systemd user session starts again, normally at login. The computer needs network access. Failed runs retry every 15 minutes, up to four starts in two hours. Any remaining weeks stay pending for the next run.

Live mode starts with the week due at the next scheduled Monday. It saves the next Monday to process in `${XDG_STATE_HOME:-$HOME/.local/state}/timecamp-seeder/next-week` after each successful week. If several Mondays pass, one invocation catches up on all pending completed weeks in order, using your current configuration. Reinstalling preserves this date. Preview mode shows the most recent completed week and leaves the saved date unchanged.

To preview the entire pending range from the repository root, run

```bash
TZ=America/Argentina/Buenos_Aires dotnet run -- seed --previous-week --dry-run \
  --catch-up-file "${XDG_STATE_HOME:-$HOME/.local/state}/timecamp-seeder/next-week"
```

Use these commands to check the schedule, read logs, pause, or resume.

```bash
systemctl --user list-timers timecamp-seeder.timer
journalctl --user -u timecamp-seeder.service -n 50
systemctl --user disable --now timecamp-seeder.timer
systemctl --user enable --now timecamp-seeder.timer
```

To change the time, run `systemctl --user edit timecamp-seeder.timer`. Clear the existing schedule before adding the replacement, then run `systemctl --user restart timecamp-seeder.timer`. For example, this runs at 10:30 on Mondays.

```ini
[Timer]
OnCalendar=
OnCalendar=Mon *-*-* 10:30:00 America/Argentina/Buenos_Aires
```

---

## Examples

### 1) Preview what would be seeded for December 2025

```bash
dotnet run -- seed --year 2025 --month 12 --dry-run
```

### 2) Seed February 2026 but skip vacation weeks (2nd and 3rd week)

```bash
dotnet run -- seed --year 2026 --month 2 --skip-weeks 2,3
```

### 3) Same as above, but treat weeks as Sunday-starting

```bash
dotnet run -- seed --year 2026 --month 2 --skip-weeks 2,3 --week-start Sunday
```

### 4) Skip a range of weeks

```bash
dotnet run -- seed --year 2026 --month 2 --skip-weeks 2-3 --dry-run
```

### 5) Preview December 2026 with automatic holiday skips

With the supplied configuration, December 8 and 25 are skipped. December 7 is a tourist bridge day and keeps its usual Monday schedule.

```bash
dotnet run -- seed --year 2026 --month 12 --dry-run
```

---

## Idempotency behavior

When the app creates an entry, it appends a marker to the note:

```
<Your Note> [tc-seed]:<seedKey>
```

On subsequent runs, it lists existing entries for the month and **skips** any entry that already contains a matching seed key.

`WorkItem` slots are handled **per day**. Their keys look like `<yyyyMMdd>|wi|...`. If any such entry exists for a date, none of that day's `WorkItem` entries are created again, even if the stories' history changed since then.

### Implications

- Editing the entry is safe **as long as you keep the seed marker in the note**.
- If you delete the marker from the note, re-running will create a duplicate entry.
- `--skip-weeks` and `--skip-days` only prevent new creation; they do **not** delete already seeded entries.

---

## Troubleshooting

### I get HTML instead of JSON

If you see `Expected JSON but got Content-Type 'text/html'`, you are hitting a web/login page, not the API.

- Use `BaseUrl = https://app.timecamp.com/third_party/api/`
- Ensure your token is correct
- Ensure `Accept: application/json` is being sent (the app already sets it)

### Overlap errors

If you get overlap validation errors, your weekday schedule creates overlapping time ranges
(or duplicated items). Adjacent boundaries are fine, overlaps are not.

Fix the weekday config for the reported date.

---

## Run as a published executable (optional)

```bash
dotnet publish -c Release -o out
./out/TimeCampSeeder seed --year 2025 --month 12 --dry-run
```
