using ControlPlane.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public static class RunnerChannelExtensions
{
    public static IServiceCollection AddRunnerAuthentication(this IServiceCollection services)
    {
        services.AddSingleton<IRunnerTokenService, RunnerTokenService>();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IRunnerTokenService>((options, tokens) =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = tokens.CreateValidationParameters();
            });

        services.AddAuthorization();
        return services;
    }

    public static IHostApplicationBuilder AddRunnerChannel(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<RunnerAuthOptions>(
            builder.Configuration.GetSection(RunnerAuthOptions.SectionName));
        builder.Services.Configure<TaskDispatcherOptions>(
            builder.Configuration.GetSection(TaskDispatcherOptions.SectionName));

        builder.Services.AddRunnerAuthentication();
        builder.Services.AddSingleton<RunnerConnectionRegistry>();
        builder.Services.AddSingleton<IRunnerConnectionRegistry>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
        builder.Services.AddSingleton<IRunnerCommandDispatcher>(sp => sp.GetRequiredService<RunnerConnectionRegistry>());
        builder.Services.AddSingleton<RunnerEventProcessor>();
        builder.Services.AddSingleton<ITaskMessagingService, TaskMessagingService>();
        builder.Services.AddSingleton<ISandboxService, SandboxService>();
        builder.Services.AddSingleton<TaskDispatcher>();
        builder.Services.AddHostedService<TaskDispatcherHostedService>();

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
