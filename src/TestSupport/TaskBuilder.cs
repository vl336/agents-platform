using Shared.Protocol;

namespace TestSupport;

/// <summary>
/// Readable fluent builder for creating test task payloads without repeating JSON boilerplate.
/// </summary>
public sealed class TaskBuilder
{
    private string _title = "Integration Test Task";
    private string _prompt = "Reply with OK";
    private string _repositoryUrl = "https://example.invalid/repo.git";
    private string _branchName = "main";
    private string _proxyProfile = "default";
    private string _harnessType = "agy";
    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);

    public static TaskBuilder Create() => new();

    public TaskBuilder WithTitle(string title)
    {
        _title = title;
        return this;
    }

    public TaskBuilder WithPrompt(string prompt)
    {
        _prompt = prompt;
        return this;
    }

    public TaskBuilder WithRepository(string repositoryUrl, string branchName = "main")
    {
        _repositoryUrl = repositoryUrl;
        _branchName = branchName;
        return this;
    }

    public TaskBuilder WithProxyProfile(string proxyProfile)
    {
        _proxyProfile = proxyProfile;
        return this;
    }

    public TaskBuilder WithHarness(HarnessType harnessType)
    {
        _harnessType = harnessType.ToString().ToLowerInvariant();
        return this;
    }

    public TaskBuilder WithOption(string key, string value)
    {
        _options[key] = value;
        return this;
    }

    public TaskBuilder SkipGitWorkspace()
    {
        _options["workspace.skipGit"] = "true";
        return this;
    }

    public object BuildApiPayload() => new
    {
        title = _title,
        prompt = _prompt,
        repositoryUrl = _repositoryUrl,
        branchName = _branchName,
        proxyProfile = _proxyProfile,
        harnessType = _harnessType,
        options = _options
    };
}
