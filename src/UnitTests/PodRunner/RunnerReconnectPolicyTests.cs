using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using PodRunner.Client;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class RunnerReconnectPolicyTests
{
    [Fact]
    public void NextRetryDelay_FollowsScheduleAndRepeatsLastDelay()
    {
        var delays = ProtocolConstants.ReconnectDelaysSeconds
            .Select(s => TimeSpan.FromSeconds(s))
            .ToArray();
        var policy = new RunnerReconnectPolicy(delays, _ => false);

        var actual = Enumerable.Range(0, 8)
            .Select(i => policy.NextRetryDelay(new RetryContext { PreviousRetryCount = i }))
            .ToArray();

        Assert.Equal(
            [
                TimeSpan.FromSeconds(0),
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30)
            ],
            actual);
    }

    [Fact]
    public void NextRetryDelay_WhenShouldStopIsTrue_ReturnsNull()
    {
        var stopped = false;
        var policy = new RunnerReconnectPolicy([TimeSpan.FromSeconds(1)], _ => stopped);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 0 }));

        stopped = true;
        Assert.Null(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 1 }));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void NextRetryDelay_WhenAuthFailureInRetryReason_ReturnsNull(HttpStatusCode statusCode)
    {
        var policy = new RunnerReconnectPolicy(
            [TimeSpan.FromSeconds(1)],
            ctx => RunnerChannelClient.IsAuthFailure(ctx.RetryReason));

        var authEx = new HttpRequestException("Auth failed", null, statusCode);
        var wrapped = new AggregateException(authEx);

        Assert.Null(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 0, RetryReason = authEx }));
        Assert.Null(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = 0, RetryReason = wrapped }));
    }
}
