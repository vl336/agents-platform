using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

public static class RunnerAuthenticationDefaults
{
    public const string Scheme = "RunnerBearer";
    public const string RunIdClaim = "sub";
    public const string TaskIdClaim = "tid";
    public const string PodNameClaim = "pod";
    public const string JtiClaim = "jti";
    public const string IssuedAtClaim = "iat";
    public const string ExpiresAtClaim = "exp";
}

public sealed class RunnerBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IRunnerTokenService tokenService)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return Task.FromResult(AuthenticateResult.Fail("Missing Authorization header."));
        }

        var header = headerValues.ToString();
        const string prefix = ProtocolConstants.AuthorizationScheme + " ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.Fail("Authorization scheme must be Bearer."));
        }

        var token = header[prefix.Length..].Trim();
        if (!tokenService.TryValidateToken(token, out var claims) || claims is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid or expired runner token."));
        }

        var identityClaims = new[]
        {
            new Claim(RunnerAuthenticationDefaults.RunIdClaim, claims.RunId.ToString("D")),
            new Claim(RunnerAuthenticationDefaults.TaskIdClaim, claims.TaskId.ToString("D")),
            new Claim(RunnerAuthenticationDefaults.PodNameClaim, claims.PodName),
            new Claim(RunnerAuthenticationDefaults.JtiClaim, claims.Jti.ToString("D")),
            new Claim(RunnerAuthenticationDefaults.IssuedAtClaim, claims.IssuedAt.ToUnixTimeSeconds().ToString()),
            new Claim(RunnerAuthenticationDefaults.ExpiresAtClaim, claims.ExpiresAt.ToUnixTimeSeconds().ToString())
        };

        var identity = new ClaimsIdentity(identityClaims, RunnerAuthenticationDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, RunnerAuthenticationDefaults.Scheme);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    public static bool TryExtractClaims(ClaimsPrincipal? user, out RunnerTokenClaims? claims)
    {
        claims = null;
        if (user is null)
        {
            return false;
        }

        var sub = user.FindFirstValue(RunnerAuthenticationDefaults.RunIdClaim);
        var tid = user.FindFirstValue(RunnerAuthenticationDefaults.TaskIdClaim);
        var pod = user.FindFirstValue(RunnerAuthenticationDefaults.PodNameClaim);
        var jti = user.FindFirstValue(RunnerAuthenticationDefaults.JtiClaim);
        var iatRaw = user.FindFirstValue(RunnerAuthenticationDefaults.IssuedAtClaim);
        var expRaw = user.FindFirstValue(RunnerAuthenticationDefaults.ExpiresAtClaim);

        if (!Guid.TryParse(sub, out var runId) ||
            !Guid.TryParse(tid, out var taskId) ||
            string.IsNullOrWhiteSpace(pod) ||
            !Guid.TryParse(jti, out var jtiGuid) ||
            !long.TryParse(iatRaw, out var iat) ||
            !long.TryParse(expRaw, out var exp))
        {
            return false;
        }

        claims = new RunnerTokenClaims(
            runId,
            taskId,
            pod,
            jtiGuid,
            DateTimeOffset.FromUnixTimeSeconds(iat),
            DateTimeOffset.FromUnixTimeSeconds(exp));
        return true;
    }
}
