using ControlPlane.Data;
using ControlPlane.Extensions;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using Shared.Protocol;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddControlPlaneDatabase("agents-platform");
builder.AddSandboxOrchestration();
builder.AddRunnerChannel();

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

await using var app = builder.Build();

var migrateOnly = args.Any(a => string.Equals(a, "--migrate-only", StringComparison.OrdinalIgnoreCase));
var autoMigrate = builder.Configuration.GetValue("Database:AutoMigrate", defaultValue: false);

if (migrateOnly || autoMigrate)
{
    using var migrationCts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        try { migrationCts.Cancel(); } catch (ObjectDisposedException) { }
    };
    EventHandler exitHandler = (_, _) =>
    {
        try { migrationCts.Cancel(); } catch (ObjectDisposedException) { }
    };

    Console.CancelKeyPress += cancelHandler;
    AppDomain.CurrentDomain.ProcessExit += exitHandler;
    try
    {
        var migrator = app.Services.GetRequiredService<ControlPlaneDatabaseMigrator>();
        await migrator.MigrateAndSeedAsync(migrationCts.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
        AppDomain.CurrentDomain.ProcessExit -= exitHandler;
    }

    if (migrateOnly)
    {
        return;
    }
}

app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();
app.MapHub<RunnerHub>(ProtocolConstants.RunnerHubPath);

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

var summaries = new[]
{
    "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
};

app.MapGet("/weatherforecast", () =>
{
    var forecast =  Enumerable.Range(1, 5).Select(index =>
        new WeatherForecast
        (
            DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
            Random.Shared.Next(-20, 55),
            summaries[Random.Shared.Next(summaries.Length)]
        ))
        .ToArray();
    return forecast;
})
.WithName("GetWeatherForecast");

app.Run();

record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}
