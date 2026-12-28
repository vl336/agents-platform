using ControlPlane.Api;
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

builder.Services.ConfigureHttpJsonOptions(options => ProtocolJson.Configure(options.SerializerOptions));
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

app.UseAuthentication();
app.UseAuthorization();

app.MapDefaultEndpoints();
app.MapControlPlaneApi();
app.MapHub<RunnerHub>(ProtocolConstants.RunnerHubPath);

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();
