namespace PodRunner.Hosting;

/// <summary>
/// Holds the process exit code produced by <see cref="PodRunnerHostedService"/>
/// so <c>Program.cs</c> can return it after the host shuts down.
/// </summary>
public sealed class PodRunnerExitCode
{
    public int Value { get; set; }
}
