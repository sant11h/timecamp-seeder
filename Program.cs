using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: true);

builder.Services.AddOptions<TimeCampOptions>()
    .Bind(builder.Configuration.GetSection("TimeCamp"))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Token), "TimeCamp:Token is required.")
    .ValidateOnStart();

builder.Services.AddOptions<AzureDevOpsOptions>()
    .Bind(builder.Configuration.GetSection("AzureDevOps"));

builder.Services.AddOptions<Dictionary<string, List<ScheduleItem>>>()
    .Bind(builder.Configuration.GetSection("TimeCampTasksConfiguration"))
    .ValidateOnStart();

builder.Services.AddHttpClient<TimeCampClient>((sp, http) =>
{
    var opt = sp.GetRequiredService<IOptions<TimeCampOptions>>().Value;

    http.BaseAddress = new Uri(opt.BaseUrl.TrimEnd('/') + "/");
    http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", opt.Token);
    http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    http.DefaultRequestHeaders.UserAgent.ParseAdd("TimeCampSeeder/1.0");
});

builder.Services.AddHttpClient<AzureDevOpsClient>((sp, http) =>
{
    var opt = sp.GetRequiredService<IOptions<AzureDevOpsOptions>>().Value;

    // Only needed when the schedule has WorkItem slots; AzureDevOpsClient validates on use.
    if (!string.IsNullOrWhiteSpace(opt.OrganizationUrl))
        http.BaseAddress = new Uri(opt.OrganizationUrl.TrimEnd('/') + "/");

    if (!string.IsNullOrWhiteSpace(opt.Pat))
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + opt.Pat)));

    http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    http.DefaultRequestHeaders.UserAgent.ParseAdd("TimeCampSeeder/1.0");
});

builder.Services.AddHttpClient<ArgentinaHolidayCalendar>();
builder.Services.AddSingleton<WorkItemTaskResolver>();
builder.Services.AddSingleton<Seeder>();

using var host = builder.Build();

var cmd = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.OrdinalIgnoreCase))?.ToLowerInvariant()
          ?? "seed";

return cmd switch
{
    "tasks" => await host.Services.GetRequiredService<Seeder>().PrintTasksAsync(),
    "seed" => await host.Services.GetRequiredService<Seeder>().SeedAsync(args),
    _ => Fail($"Unknown command '{cmd}'. Use: tasks | seed")
};

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}
