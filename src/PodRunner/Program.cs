using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PodRunner.Hosting;

if (!PodRunnerConfiguration.TryFromEnvironment(
        Environment.GetEnvironmentVariable,
        out var configuration,
        out var errorMessage))
{
    Console.Error.WriteLine(errorMessage);
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddPodRunner(configuration!);

var host = builder.Build();
try
{
    await host.RunAsync();
    return host.Services.GetRequiredService<PodRunnerExitCode>().Value;
}
finally
{
    if (host is IAsyncDisposable asyncDisposable)
    {
        await asyncDisposable.DisposeAsync();
    }
    else
    {
        host.Dispose();
    }
}
