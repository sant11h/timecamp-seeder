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
    ]
  }
}
```

### Notes

- Prefer `TaskId`. Task names/paths are not stable and may not be unique.
- Times must be **strict `HH:mm`** (24h clock).
- Intervals must be **non-overlapping** per day (adjacent boundaries like `08:00-09:00` then `09:00-10:00` are allowed).
- Midnight-crossing entries (e.g. `22:00` → `02:00`) are **not supported**.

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

---

## Idempotency behavior

When the app creates an entry, it appends a marker to the note:

```
<Your Note> [tc-seed]:<seedKey>
```

On subsequent runs, it lists existing entries for the month and **skips** any entry that already contains a matching seed key.

### Implications

- Editing the entry is safe **as long as you keep the seed marker in the note**.
- If you delete the marker from the note, re-running will create a duplicate entry.
- `--skip-weeks` only prevents new creation; it does **not** delete already seeded entries.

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
