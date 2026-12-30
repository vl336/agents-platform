using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ControlPlane.Orchestration;

public static class SandboxOrchestrationExtensions
{
    public static IHostApplicationBuilder AddSandboxOrchestration(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<SandboxOrchestrationOptions>(
            builder.Configuration.GetSection(SandboxOrchestrationOptions.SectionName));

        builder.Services.AddOptions<ProxyOptions>()
            .Bind(builder.Configuration.GetSection(ProxyOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ProxyOptions>, ProxyOptionsValidator>();

        var mode = builder.Configuration
            .GetSection(SandboxOrchestrationOptions.SectionName)
            .GetValue<string>(nameof(SandboxOrchestrationOptions.Mode)) ?? "Mock";

        if (string.Equals(mode, "Kubernetes", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton<IKubernetes>(sp =>
            {
                var opts = sp.GetRequiredService<IOptions<SandboxOrchestrationOptions>>().Value;
                var config = KubernetesClientConfiguration.IsInCluster()
                    ? KubernetesClientConfiguration.InClusterConfig()
                    : KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: opts.KubeContext);
                return new Kubernetes(config);
            });
            builder.Services.AddSingleton<ISandboxOrchestrator, KubernetesSandboxOrchestrator>();
        }
        else if (string.Equals(mode, "Mock", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton<ISandboxOrchestrator, LocalMockSandboxOrchestrator>();
        }
        else
        {
            throw new InvalidOperationException(
                $"Invalid {SandboxOrchestrationOptions.SectionName}:{nameof(SandboxOrchestrationOptions.Mode)} value '{mode}'. Expected 'Kubernetes' or 'Mock'.");
        }

        builder.Services.AddSingleton<SandboxReconciler>();
        builder.Services.AddHostedService<SandboxReconcilerHostedService>();

        return builder;
    }
}
