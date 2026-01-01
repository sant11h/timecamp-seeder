using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<TimeCampOptions>()
    .Bind(builder.Configuration.GetSection("TimeCamp"))
    .Validate(o => !string.IsNullOrWhiteSpace(o.Token), "TimeCamp:Token is required.")
    .ValidateOnStart();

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