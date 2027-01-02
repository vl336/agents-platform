using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;

namespace PodRunner.Hosting;

public static class PodRunnerServiceCollectionExtensions
{
    public static IServiceCollection AddPodRunner(
        this IServiceCollection services,
        PodRunnerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(configuration.Channel);
        services.AddSingleton(configuration.EgressGuard);
        services.AddSingleton(configuration.Runtime);
        services.AddSingleton<PodRunnerExitCode>();

        services.AddSingleton<IRunnerChannelClient, RunnerChannelClient>();
        services.AddSingleton<IEgressGuard, EgressGuard>();
        services.AddSingleton<IGitWorkspacePreparer, GitWorkspacePreparer>();

        services.AddSingleton<IAgyAuthAdapter, AgyAuthAdapter>();
        services.AddSingleton<IAgentHarness, MockAgentHarness>();
        services.AddSingleton<IAgentHarness, AgyAgentHarness>();
        services.AddSingleton<IHarnessFactory, HarnessRegistry>();

        services.AddSingleton<RunnerInteractiveAuthHandler>();
        services.AddSingleton<IInteractiveAuthHandler>(sp => sp.GetRequiredService<RunnerInteractiveAuthHandler>());
        services.AddSingleton<IHarnessEventSink, RunnerHarnessEventSink>();

        services.AddSingleton(sp => new RunOrchestrator(
            sp.GetRequiredService<IRunnerChannelClient>(),
            sp.GetRequiredService<IEgressGuard>(),
            sp.GetRequiredService<PodRunnerRuntimeOptions>().ProxyUri,
            sp.GetRequiredService<PodRunnerRuntimeOptions>().ControlPlaneUrl,
            sp.GetRequiredService<IGitWorkspacePreparer>(),
            sp.GetRequiredService<IHarnessFactory>(),
            sp.GetRequiredService<PodRunnerRuntimeOptions>().WorkspaceDirectory,
            sp.GetRequiredService<ILogger<RunOrchestrator>>(),
            sp.GetRequiredService<RunnerInteractiveAuthHandler>(),
            sp.GetRequiredService<IHarnessEventSink>()));

        services.AddHostedService<PodRunnerHostedService>();
        return services;
    }
}
