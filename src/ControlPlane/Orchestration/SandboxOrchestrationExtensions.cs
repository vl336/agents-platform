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
        else
        {
            builder.Services.AddSingleton<ISandboxOrchestrator, LocalMockSandboxOrchestrator>();
        }

        builder.Services.AddSingleton<SandboxReconciler>();
        builder.Services.AddHostedService<SandboxReconcilerHostedService>();

        return builder;
    }
}
