using System.ComponentModel.DataAnnotations;
using ControlPlane.Api;
using ControlPlane.Api.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class ApiRequestValidationTests
{
    [Fact]
    public void CreateTaskRequest_ValidModel_PassesValidation()
    {
        var request = new CreateTaskRequest(
            Title: "Implement API validation",
            Prompt: "Move validation into attributes",
            RepositoryUrl: "https://example.invalid/repo.git",
            BranchName: "ershov/api-validation",
            HarnessType: HarnessType.Mock,
            Options: new Dictionary<string, string>
            {
                ["agy.model"] = "gemini-2.5/pro:latest",
                ["agy.effort"] = "high",
                ["agy.mode"] = "plan"
            });

        var results = Validate(request);
        Assert.Empty(results);
    }

    [Theory]
    [InlineData("", "p", "https://example.invalid/r.git", "main", "Title")]
    [InlineData("   ", "p", "https://example.invalid/r.git", "main", "Title")]
    [InlineData("t", " ", "https://example.invalid/r.git", "main", "Prompt")]
    [InlineData("t", "p", "ssh://git@example.invalid/r.git", "main", "RepositoryUrl")]
    [InlineData("t", "p", "https://user:pass@example.invalid/r.git", "main", "RepositoryUrl")]
    [InlineData("t", "p", "https://example.invalid/r.git", "bad..branch", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "feature/foo.lock", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "@", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "-leading-dash", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "/leading-slash", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "trailing-slash/", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "trailing-dot.", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "a//b", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "a@{b}", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", ".hidden", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "bad~name", "BranchName")]
    [InlineData("t", "p", "https://example.invalid/r.git", "bad\\name", "BranchName")]
    public void CreateTaskRequest_InvalidFields_FailValidation(
        string title,
        string prompt,
        string repoUrl,
        string branchName,
        string expectedMember)
    {
        var request = new CreateTaskRequest(title, prompt, repoUrl, branchName);
        var results = Validate(request);
        Assert.Contains(results, r => r.MemberNames.Contains(expectedMember));
    }

    [Fact]
    public void CreateTaskRequest_StringLengthsAndEnum_FailValidation()
    {
        var longTitle = new CreateTaskRequest(
            new string('a', 201),
            "prompt",
            "https://example.invalid/repo.git",
            "main");
        Assert.NotEmpty(Validate(longTitle));

        var longRepo = new CreateTaskRequest(
            "title",
            "prompt",
            "https://example.invalid/" + new string('a', 490),
            "main");
        Assert.NotEmpty(Validate(longRepo));

        var longBranch = new CreateTaskRequest(
            "title",
            "prompt",
            "https://example.invalid/repo.git",
            new string('a', 201));
        Assert.NotEmpty(Validate(longBranch));

        var invalidHarness = new CreateTaskRequest(
            "title",
            "prompt",
            "https://example.invalid/repo.git",
            "main",
            HarnessType: (HarnessType)999);
        Assert.NotEmpty(Validate(invalidHarness));
    }

    [Theory]
    [InlineData("egressGuard.allowSkip")]
    [InlineData("workspace.skipGit")]
    public void CreateTaskRequest_InsecureDevOptions_DependOnEnvironmentAndConfiguration(string optionKey)
    {
        var request = new CreateTaskRequest(
            "title",
            "prompt",
            "https://example.invalid/repo.git",
            "main",
            Options: new Dictionary<string, string> { [optionKey] = "true" });

        Assert.NotEmpty(Validate(request));

        var devServices = BuildServices(Environments.Development, allowInsecure: false);
        Assert.Empty(Validate(request, devServices));

        var prodAllowedServices = BuildServices(Environments.Production, allowInsecure: true);
        Assert.Empty(Validate(request, prodAllowedServices));

        var prodDeniedServices = BuildServices(Environments.Production, allowInsecure: false);
        Assert.NotEmpty(Validate(request, prodDeniedServices));
    }

    [Fact]
    public void CreateTaskRequest_OptionsLimitsAndValues_Enforced()
    {
        // Boundaries: 0 and 20 valid (with allowed keys only tested on 0; 21 fails)
        Assert.Empty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: new Dictionary<string, string>())));

        var tooMany = Enumerable.Range(0, TaskOptionsAttribute.MaxOptionsCount + 1)
            .ToDictionary(i => $"mock.k{i}", _ => "v");
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: tooMany)));

        var tooLongKey = new Dictionary<string, string> { [new string('k', TaskOptionsAttribute.MaxOptionKeyLength + 1)] = "v" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: tooLongKey)));

        var emptyKey = new Dictionary<string, string> { [" "] = "v" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: emptyKey)));

        var tooLongVal = new Dictionary<string, string> { ["mock.targetFile"] = new string('v', TaskOptionsAttribute.MaxOptionValueLength + 1) };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: tooLongVal)));

        var validCaseInsensitive = new Dictionary<string, string>
        {
            ["agy.effort"] = "HIGH",
            ["agy.mode"] = "AUTO"
        };
        Assert.Empty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: validCaseInsensitive)));

        var badModelDash = new Dictionary<string, string> { ["agy.model"] = "-starts-with-dash" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: badModelDash)));

        var badModelChar = new Dictionary<string, string> { ["agy.model"] = "model with space" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: badModelChar)));

        var badModelLen = new Dictionary<string, string> { ["agy.model"] = new string('m', 129) };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: badModelLen)));

        var badEffort = new Dictionary<string, string> { ["agy.effort"] = "extreme" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: badEffort)));

        var badMode = new Dictionary<string, string> { ["agy.mode"] = "bypass" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: badMode)));

        var unknownKey = new Dictionary<string, string> { ["evil.flag"] = "1" };
        Assert.NotEmpty(Validate(new CreateTaskRequest("t", "p", "https://example.invalid/r.git", "main", Options: unknownKey)));
    }

    [Fact]
    public void SendMessageRequest_ValidatesContent()
    {
        Assert.Empty(Validate(new SendMessageRequest("hello")));
        Assert.NotEmpty(Validate(new SendMessageRequest("")));
        Assert.NotEmpty(Validate(new SendMessageRequest("   ")));
    }

    [Fact]
    public void SubmitAuthCodeRequest_ValidatesRequestIdAndCode()
    {
        Assert.Empty(Validate(new SubmitAuthCodeRequest(Guid.NewGuid(), "123456")));
        Assert.NotEmpty(Validate(new SubmitAuthCodeRequest(Guid.Empty, "123456")));
        Assert.NotEmpty(Validate(new SubmitAuthCodeRequest(Guid.NewGuid(), "  ")));
    }

    [Fact]
    public void UpsertProxyProfileRequest_ValidatesAllFields()
    {
        Assert.Empty(Validate(new UpsertProxyProfileRequest(1080, "198.51.100.1", "198.51.100.0/24", true, "EU proxy")));
        Assert.Empty(Validate(new UpsertProxyProfileRequest(1080, "2001:db8::1", "2001:db8::/32", true, "IPv6 proxy")));
        Assert.Empty(Validate(new UpsertProxyProfileRequest(65535, "   ", null, false, null)));

        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(0)));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(65536)));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(1080, ExpectedExitIp: "999.999.999.999")));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(1080, ExpectedExitIp: new string('1', 65))));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(1080, ExpectedExitCidr: "198.51.100.0/99")));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(1080, ExpectedExitCidr: new string('1', 65))));
        Assert.NotEmpty(Validate(new UpsertProxyProfileRequest(1080, Description: new string('x', 501))));
    }

    [Fact]
    public void NotEmptyGuidAttribute_AllowsNullForOptionalGuid()
    {
        var attr = new NotEmptyGuidAttribute();
        Assert.True(attr.IsValid(null));
        Assert.False(attr.IsValid(Guid.Empty));
        Assert.True(attr.IsValid(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("eu-proxy", true)]
    [InlineData("a", true)]
    [InlineData("EU-Proxy", false)]
    [InlineData("-bad", false)]
    [InlineData("", false)]
    public void DnsLabelAttribute_ValidatesLabels(string value, bool expectedValid)
    {
        var attr = new DnsLabelAttribute();
        var result = attr.GetValidationResult(value, new ValidationContext(value) { MemberName = "name" });
        Assert.Equal(expectedValid, result == ValidationResult.Success);
        if (!expectedValid)
        {
            Assert.DoesNotContain("(Parameter '", result!.ErrorMessage, StringComparison.Ordinal);
        }
    }

    private static List<ValidationResult> Validate(object instance, IServiceProvider? serviceProvider = null)
    {
        var context = new ValidationContext(instance, serviceProvider, items: null);
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(instance, context, results, validateAllProperties: true);
        return results;
    }

    private static IServiceProvider BuildServices(string environmentName, bool allowInsecure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment(environmentName));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sandbox:AllowInsecureOptions"] = allowInsecure.ToString()
            })
            .Build());
        return services.BuildServiceProvider();
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
