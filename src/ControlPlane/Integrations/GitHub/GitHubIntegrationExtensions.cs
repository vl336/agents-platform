using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ControlPlane.Integrations.GitHub;

public static class GitHubIntegrationExtensions
{
    private const int MaxWebhookBodyBytes = 1024 * 1024; // 1 MiB

    public static IHostApplicationBuilder AddGitHubIntegration(this IHostApplicationBuilder builder)
    {
        builder.Services.Configure<GitHubIntegrationOptions>(
            builder.Configuration.GetSection(GitHubIntegrationOptions.SectionName));

        builder.Services.AddHttpClient(GitHubApiClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });

        builder.Services.AddSingleton<IIssueTrackerAdapter, GitHubApiClient>();
        builder.Services.AddSingleton<IssueTrackerPublisher>();
        builder.Services.AddSingleton<IIssueTrackerPublisher>(sp => sp.GetRequiredService<IssueTrackerPublisher>());
        builder.Services.AddHostedService<IssueTrackerPublisherWorker>();
        builder.Services.AddSingleton<ISandboxVcsTokenProvider, GitHubSandboxTokenProvider>();
        builder.Services.AddSingleton<GitHubWebhookHandler>();

        return builder;
    }

    public static IEndpointRouteBuilder MapGitHubWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/webhooks/github", HandleGitHubWebhookAsync);
        return app;
    }

    private static async Task<IResult> HandleGitHubWebhookAsync(
        HttpContext httpContext,
        GitHubWebhookHandler handler,
        IOptions<GitHubIntegrationOptions> optionsAccessor,
        CancellationToken ct)
    {
        var secret = optionsAccessor.Value.ResolveWebhookSecret();
        if (string.IsNullOrWhiteSpace(secret))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var deliveryId = httpContext.Request.Headers["X-GitHub-Delivery"].ToString();
        var eventType = httpContext.Request.Headers["X-GitHub-Event"].ToString();
        var signature = httpContext.Request.Headers["X-Hub-Signature-256"].ToString();

        if (string.IsNullOrWhiteSpace(deliveryId) || deliveryId.Length > 128 || string.IsNullOrWhiteSpace(eventType))
        {
            return Results.BadRequest(new { error = "Missing required X-GitHub-Delivery or X-GitHub-Event header." });
        }

        byte[] bodyBytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await httpContext.Request.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxWebhookBodyBytes)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }

                ms.Write(buffer, 0, read);
            }

            bodyBytes = ms.ToArray();
        }

        if (!GitHubWebhookSignatureValidator.Verify(bodyBytes, signature, secret))
        {
            return Results.Unauthorized();
        }

        var rawPayload = Encoding.UTF8.GetString(bodyBytes);
        var result = await handler.HandleAsync(deliveryId, eventType, rawPayload, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            status = result.Status.ToString().ToLowerInvariant(),
            result.Reason,
            result.TaskId,
            result.CreatedNewTask
        });
    }
}
