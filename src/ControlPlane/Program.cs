using ControlPlane.Api;
using ControlPlane.Data;
using ControlPlane.Extensions;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Shared.Protocol;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddProxyConfigurationFile();
builder.AddServiceDefaults();
builder.AddControlPlaneDatabase("agents-platform");
builder.AddSandboxOrchestration();
builder.AddRunnerChannel();
builder.Services.Configure<GitHubSandboxTokenOptions>(
    builder.Configuration.GetSection(GitHubSandboxTokenOptions.SectionName));
builder.Services.AddSingleton<GitHubSandboxTokenProvider>();

builder.Services.ConfigureHttpJsonOptions(options => ProtocolJson.Configure(options.SerializerOptions));
builder.Services.AddControlPlaneApi();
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
        await migrator.MigrateAsync(migrationCts.Token);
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

// L4 port separation defense-in-depth:
// When ControlPlane:OperatorApiPort is configured (e.g. 8081 in K8s while 8080 is exposed to agent-sandboxes),
// block all /api/* requests arriving on any other port (such as the runner SignalR port 8080).
var operatorApiPort = builder.Configuration.GetValue<int?>("ControlPlane:OperatorApiPort");
if (operatorApiPort is > 0)
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api") &&
            context.Connection.LocalPort != operatorApiPort.Value)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Operator API is not exposed on the runner port." });
            return;
        }

        await next();
    });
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
