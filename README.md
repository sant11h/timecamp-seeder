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

## Azure DevOps work items

The business automation creates a TimeCamp task for each Azure DevOps user story, and the task name contains the story ID.
A schedule slot can use those tasks instead of a fixed `TaskId`:

```json
{ "From": "10:00", "To": "13:00", "Source": "WorkItem", "FallbackTaskId": "70681701", "Note": "Project / Dev" }
```

For each date, the seeder:

1. Runs a WIQL `ASOF` query to find the user stories **assigned to you** and in an `ActiveStates` state on that date, at `AsOfTime` local time. Dates in the future use the current state.
2. Finds each story's TimeCamp task through its `external_task_id` (`ado-<project-guid>-<storyId>`). If a task has no external ID, it falls back to a name starting with `<storyId> - `.
   Stories with no task, or whose task is outside `TimeCampTaskRoot`, are skipped with a `WARN`.
   If the automation created duplicate tasks, archived ones are skipped and the lowest remaining ID is used.
3. Splits the day's total `WorkItem` time evenly across those stories, in story ID order, filling the slots in order.
   For example, with 08-09, 10-13 and 14-17 and two stories: story A gets 08:00-09:00 and 10:00-12:30, and story B gets 12:30-13:00 and 14:00-17:00.
4. Falls back to `FallbackTaskId` (with `Note`) when no story was active that day.

Slots that use a fixed `TaskId` (e.g. Agile PM) behave as before.

### Configuration

```json
"AzureDevOps": {
  "OrganizationUrl": "https://dev.azure.com/your-org",
  "Project": "Your Project",
  "Pat": "",
  "WorkItemType": "User Story",
  "ActiveStates": [ "Active" ],
  "AsOfTime": "12:00",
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
- `seed`  — seed a month based on weekday configuration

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

Seeds all matching weekdays for a specific month and year.

**Required arguments**

- `--year <YYYY>`
- `--month <1-12>`

**Optional arguments**

- `--dry-run`  
  Prints what would be created, but does not POST entries.  
  (Still reads existing entries to compute idempotency / skip count.)

- `--skip-weeks <list>`  
  Skips seeding for the given **week-of-month indices**.  
  Accepts comma-separated values and ranges:
  - `2,3`
  - `2-4`
  - `2,4-5`

  Week-of-month is computed as the **calendar row** containing the 1st, with weeks starting on `--week-start` (default Monday).

- `--skip-days <list>`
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

### 5) Seed May 2026 but skip Argentina festive days on May 1 and May 25

```bash
dotnet run -- seed --year 2026 --month 5 --skip-days 1,25 --dry-run
```

---

## Idempotency behavior

When the app creates an entry, it appends a marker to the note:

```
<Your Note> [tc-seed]:<seedKey>
```

On subsequent runs, it lists existing entries for the month and **skips** any entry that already contains a matching seed key.

`WorkItem` slots are handled **per day**. Their keys look like `<yyyyMMdd>|wi|...`. If any such entry exists for a date, none of that day's `WorkItem` entries are created again, even if the set of active stories changed since then.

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
