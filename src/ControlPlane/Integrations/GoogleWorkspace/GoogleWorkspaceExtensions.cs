using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ControlPlane.Integrations.GoogleWorkspace;

public static class GoogleWorkspaceExtensions
{
    public static IHostApplicationBuilder AddGoogleWorkspaceIntegration(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<GoogleWorkspaceOptions>(
            builder.Configuration.GetSection(GoogleWorkspaceOptions.SectionName));

        builder.Services.AddHttpClient(GoogleWorkspaceTokenService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });

        builder.Services.AddSingleton<IGoogleWorkspaceTokenService, GoogleWorkspaceTokenService>();
        return builder;
    }

    public static IEndpointRouteBuilder MapGoogleWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/integrations/google-workspace/status", (IOptions<GoogleWorkspaceOptions> optionsAccessor) =>
        {
            var opts = optionsAccessor.Value;
            return Results.Ok(new
            {
                configured = opts.IsConfigured(),
                tokenEndpoint = opts.TokenEndpoint,
                docsApiBaseUrl = opts.DocsApiBaseUrl,
                scopes = opts.Scopes,
                mcpConfigured = !string.IsNullOrWhiteSpace(opts.McpServerCommand)
            });
        });

        return app;
    }
}
