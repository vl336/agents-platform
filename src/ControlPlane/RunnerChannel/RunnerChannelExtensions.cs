using ControlPlane.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public static class RunnerChannelExtensions
{
    public static IHostApplicationBuilder AddRunnerChannel(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<RunnerAuthOptions>(
            builder.Configuration.GetSection(RunnerAuthOptions.SectionName));
        builder.Services.Configure<TaskDispatcherOptions>(
            builder.Configuration.GetSection(TaskDispatcherOptions.SectionName));

        builder.Services.AddSingleton<ISessionStateProtector, AesGcmSessionStateProtector>();
        builder.Services.AddSingleton<IRunnerTokenService, RunnerTokenService>();
        builder.Services.AddSingleton<RunnerConnectionRegistry>();
        builder.Services.AddSingleton<IRunnerCommandDispatcher>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
        builder.Services.AddSingleton<RunnerEventProcessor>();
        builder.Services.AddSingleton<ITaskMessagingService, TaskMessagingService>();
        builder.Services.AddSingleton<TaskDispatcher>();
        builder.Services.AddHostedService<TaskDispatcherHostedService>();

        builder.Services
            .AddAuthentication(RunnerAuthenticationDefaults.Scheme)
            .AddScheme<AuthenticationSchemeOptions, RunnerBearerAuthenticationHandler>(
                RunnerAuthenticationDefaults.Scheme,
                _ => { });

        builder.Services.AddAuthorization();

        builder.Services
            .AddSignalR(options =>
            {
                options.MaximumReceiveMessageSize = ProtocolConstants.MaxMessageSizeBytes;
                options.KeepAliveInterval = TimeSpan.FromSeconds(ProtocolConstants.ServerKeepAliveIntervalSeconds);
                options.ClientTimeoutInterval = TimeSpan.FromSeconds(ProtocolConstants.ServerClientTimeoutSeconds);
            })
            .AddJsonProtocol(options => ProtocolJson.Configure(options.PayloadSerializerOptions));

        return builder;
    }
}
