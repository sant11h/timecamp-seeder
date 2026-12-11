using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using Xunit;

public class ArgentinaHolidayTests
{
    private static object Holiday(string date, string type, string scope = "Country") => new
    {
        item = new
        {
            name = "Example",
            startDate = date,
            additionalProperty = new { name = "tipo", value = type },
            location = new Dictionary<string, string> { ["@type"] = scope, ["name"] = "Argentina" }
        }
    };

    private static HttpResponseMessage Calendar(params object[] events) => new()
    {
        Content = JsonContent.Create(new { mainEntity = new { itemListElement = events } })
    };

    [Fact]
    public async Task OnlyNationalInamoviblesInRequestedYearCount()
    {
        var calendar = new ArgentinaHolidayCalendar(new HttpClient(new Handler(request =>
        {
            Assert.EndsWith("/holidays-2026-es.json", request.RequestUri!.AbsolutePath);
            return Calendar(
                Holiday("2026-02-16", "inamovible"),
                Holiday("2026-03-23", "turistico"),
                Holiday("2026-04-02", "inamovible"),
                Holiday("2026-04-02", "no_laborable"),
                Holiday("2026-04-03", "inamovible"),
                Holiday("2026-04-08", "no_laborable"),
                Holiday("2026-08-17", "trasladable"),
                Holiday("2026-11-09", "inamovible"),
                Holiday("2026-11-10", "especial"),
                Holiday("2026-11-11", "inamovible", "State"),
                Holiday("2027-01-01", "inamovible"));
        })));

        var holidays = await calendar.GetImmovableAsync(2026, default);
        Assert.Equal(new DateOnly[] { new(2026, 2, 16), new(2026, 4, 2), new(2026, 4, 3), new(2026, 11, 9) },
            holidays.Keys.Order());
    }

    [Theory]
    [InlineData(2025, "01-01 03-03 03-04 03-24 04-02 04-18 05-01 05-25 06-20 07-09 12-08 12-25")]
    [InlineData(2027, "01-01 02-08 02-09 03-24 03-26 04-02 05-01 05-25 06-20 07-09 12-08 12-25")]
    [InlineData(2021, "01-01 02-15 02-16 03-24 04-02 05-01 05-25 06-20 07-09 12-08 12-25")]
    public async Task MissingCalendarUsesRecurringDatesIncludingCarnavalAndGoodFriday(int year, string expected)
    {
        var calendar = new ArgentinaHolidayCalendar(new HttpClient(new Handler(_ => new(HttpStatusCode.NotFound))));
        var holidays = await calendar.GetImmovableAsync(year, default);
        Assert.Equal(expected.Split(' '), holidays.Keys.Order().Select(d => d.ToString("MM-dd")));
    }

    [Fact]
    public async Task ServerFailureAndEmptyCalendarAreErrors()
    {
        var failed = new ArgentinaHolidayCalendar(new HttpClient(new Handler(_ => new(HttpStatusCode.ServiceUnavailable))));
        var empty = new ArgentinaHolidayCalendar(new HttpClient(new Handler(_ => Calendar())));
        await Assert.ThrowsAsync<HttpRequestException>(() => failed.GetImmovableAsync(2026, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => empty.GetImmovableAsync(2026, default));
    }

    [Theory]
    [InlineData(true, "2026-11-23 2026-11-30")]
    [InlineData(false, "2026-11-09 2026-11-23 2026-11-30")]
    public async Task SeederCombinesCalendarWithManualDayAndWeekSkips(bool enabled, string expected)
    {
        var created = new List<string>();
        var calendar = new ArgentinaHolidayCalendar(new HttpClient(new Handler(_ =>
        {
            Assert.True(enabled);
            return Calendar(Holiday("2026-11-09", "inamovible"), Holiday("2026-11-23", "trasladable"));
        })));
        var schedule = new Dictionary<string, List<ScheduleItem>>
        {
            ["Monday"] = [new() { From = "09:00", To = "10:00", TaskId = "1" }]
        };
        var seeder = CreateSeeder(calendar, enabled, schedule, created);
        await seeder.SeedAsync(["--year", "2026", "--month", "11", "--skip-days", "2", "--skip-weeks", "4"]);
        Assert.Equal(expected.Split(' '), created);
    }

    [Theory]
    [InlineData("2027-01-04T12:00:00Z")]
    [InlineData("2027-01-11T01:00:00Z")] // Still Sunday in Buenos Aires after a delayed start.
    public async Task PreviousWeekUsesLocalDatesAndBothHolidayCalendars(string now)
    {
        var created = new List<string>();
        var calendar = new ArgentinaHolidayCalendar(new HttpClient(new Handler(request =>
            request.RequestUri!.AbsolutePath.Contains("2026")
                ? Calendar(Holiday("2026-12-25", "inamovible"))
                : Calendar(Holiday("2027-01-01", "inamovible")))));
        var schedule = Enum.GetNames<DayOfWeek>().ToDictionary(day => day,
            _ => new List<ScheduleItem> { new() { From = "09:00", To = "10:00", TaskId = "1" } });
        var seeder = CreateSeeder(calendar, true, schedule, created, new Clock(DateTimeOffset.Parse(now)));

        await seeder.SeedAsync(["--previous-week", "--dry-run"]);
        Assert.Empty(created);
        await seeder.SeedAsync(["--previous-week"]);
        Assert.Equal(new[] { "2026-12-28", "2026-12-29", "2026-12-30", "2026-12-31", "2027-01-02", "2027-01-03" }, created);
    }

    [Fact]
    public async Task CatchUpResumesAfterFailureAndNeverAdvancesOnPreview()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "next-week");
            await File.WriteAllTextAsync(file, "2026-12-21\n");
            var args = new[] { "--previous-week", "--catch-up-file", file };
            var created = new List<string>();
            var offline = false;
            var calendar = new ArgentinaHolidayCalendar(new HttpClient(new Handler(request =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("2026"))
                    return Calendar(Holiday("2026-12-25", "inamovible"));
                if (offline) return new(HttpStatusCode.ServiceUnavailable);
                return Calendar(Holiday("2027-01-01", "inamovible"));
            })));
            var schedule = new Dictionary<string, List<ScheduleItem>>
            {
                ["Monday"] = [new() { From = "09:00", To = "10:00", TaskId = "1" }],
                ["Friday"] = [new() { From = "09:00", To = "10:00", TaskId = "1" }]
            };
            var clock = new Clock(DateTimeOffset.Parse("2027-01-13T12:00:00Z"));
            var seeder = CreateSeeder(calendar, true, schedule, created, clock, [new(2027, 1, 4)]);

            await seeder.SeedAsync([.. args, "--dry-run"]);
            Assert.Empty(created);
            Assert.Equal("2026-12-21", File.ReadAllText(file).Trim());

            offline = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => seeder.SeedAsync(args));
            Assert.Equal("2026-12-28", File.ReadAllText(file).Trim());
            Assert.Equal(new[] { "2026-12-21" }, created);

            offline = false;
            await seeder.SeedAsync(args);
            await seeder.SeedAsync(args);
            Assert.Equal("2027-01-11", File.ReadAllText(file).Trim());
            Assert.Equal(new[] { "2026-12-21", "2026-12-28", "2027-01-08" }, created);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires");
    }

    private static Seeder CreateSeeder(ArgentinaHolidayCalendar calendar, bool enabled,
        Dictionary<string, List<ScheduleItem>> schedule, List<string> created, TimeProvider? clock = null,
        DateOnly[]? skipDates = null)
    {
        var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                using var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStream());
                created.Add(body.RootElement.GetProperty("date").GetString()!);
            }
            return new HttpResponseMessage { Content = JsonContent.Create(new { }) };
        })) { BaseAddress = new Uri("https://example.test/") };
        var options = Options.Create(new TimeCampOptions { SkipArgentinaImmovableHolidays = enabled, SkipDates = skipDates ?? [] });
        var client = new TimeCampClient(http, options);
        var azure = Options.Create(new AzureDevOpsOptions());
        var resolver = new WorkItemTaskResolver(new AzureDevOpsClient(http, azure), client, azure);
        return new Seeder(client, options, Options.Create(schedule), resolver, calendar, clock);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }
}
