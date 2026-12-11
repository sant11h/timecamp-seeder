using System.Globalization;
using System.Net;
using System.Text.Json;

public sealed class ArgentinaHolidayCalendar(HttpClient http)
{
    public async Task<Dictionary<DateOnly, string>> GetImmovableAsync(int year, CancellationToken ct)
    {
        // The annual JSON used by https://www.argentina.gob.ar/feriados.
        var url = $"https://www.argentina.gob.ar/sites/default/files/holidays-{year}-es.json";
        using var response = await http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && year >= 2018)
        {
            Console.Error.WriteLine($"WARN\tNo official calendar found for {year}. Using recurring feriados inamovibles only. One-off holidays may be missing.");
            return RecurringHolidays(year);
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var calendar = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var events = calendar.RootElement.GetProperty("mainEntity").GetProperty("itemListElement");
        var holidays = new Dictionary<DateOnly, string>();
        foreach (var entry in events.EnumerateArray())
        {
            var item = entry.GetProperty("item");
            if (item.GetProperty("additionalProperty").GetProperty("value").GetString() != "inamovible")
                continue;

            var location = item.GetProperty("location");
            if (location.GetProperty("@type").GetString() != "Country" || location.GetProperty("name").GetString() != "Argentina")
                continue;

            // The feed can include New Year's Day of the following year.
            var date = DateOnly.ParseExact(item.GetProperty("startDate").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (date.Year == year)
                holidays[date] = item.GetProperty("name").GetString() ?? "Feriado nacional";
        }

        if (holidays.Count == 0)
            throw new InvalidDataException($"No national feriados inamovibles found for {year} in {url}.");

        return holidays;
    }

    // Ley 27.399, Art. 1. Two holidays can coincide, e.g. Good Friday and April 2.
    private static Dictionary<DateOnly, string> RecurringHolidays(int year)
    {
        var easter = EasterSunday(year);
        return new Dictionary<DateOnly, string>
        {
            [new(year, 1, 1)] = "Año Nuevo",
            [easter.AddDays(-48)] = "Lunes de Carnaval",
            [easter.AddDays(-47)] = "Martes de Carnaval",
            [new(year, 3, 24)] = "Día de la Memoria",
            [new(year, 4, 2)] = "Día del Veterano y de los Caídos en la Guerra de Malvinas",
            [easter.AddDays(-2)] = "Viernes Santo",
            [new(year, 5, 1)] = "Día del Trabajador",
            [new(year, 5, 25)] = "Revolución de Mayo",
            [new(year, 6, 20)] = "Día de la Bandera",
            [new(year, 7, 9)] = "Día de la Independencia",
            [new(year, 12, 8)] = "Inmaculada Concepción de María",
            [new(year, 12, 25)] = "Navidad"
        };
    }

    // Meeus/Jones/Butcher Gregorian Easter algorithm.
    private static DateOnly EasterSunday(int year)
    {
        var a = year % 19;
        var b = year / 100;
        var c = year % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var value = h + l - 7 * m + 114;
        return new DateOnly(year, value / 31, value % 31 + 1);
    }
}
