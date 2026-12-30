using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class TaskOptionsAttribute : ValidationAttribute
{
    public const int MaxOptionsCount = 20;
    public const int MaxOptionKeyLength = 64;
    public const int MaxOptionValueLength = 256;

    private static readonly HashSet<string> AllowedOptionKeys = new(
        [
            "mock.targetFile",
            "mock.steps",
            "mock.stepDelayMs",
            "mock.waitForUserMessages",
            "mock.requireAuth",
            "mock.authUrl",
            "mock.expectedAuthCode",
            "mock.authTimeoutSeconds",
            "mock.fail",
            "agy.model",
            "agy.effort",
            "agy.mode"
        ],
        StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedAgyEfforts = new(
        ["none", "low", "medium", "high", "xhigh", "max"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedAgyModes = new(
        ["accept-edits", "auto", "plan"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> InsecureDevOnlyOptionKeys = new(
        [
            "egressGuard.allowSkip",
            "workspace.skipGit"
        ],
        StringComparer.Ordinal);

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null)
        {
            return ValidationResult.Success;
        }

        if (value is not IDictionary<string, string> options)
        {
            return ValidationResultHelper.CreateError("Options must be a key-value dictionary of strings.", validationContext);
        }

        if (options.Count == 0)
        {
            return ValidationResult.Success;
        }

        if (options.Count > MaxOptionsCount)
        {
            return ValidationResultHelper.CreateError($"Options cannot contain more than {MaxOptionsCount} entries.", validationContext);
        }

        var environment = validationContext.GetService(typeof(IHostEnvironment)) as IHostEnvironment;
        var configuration = validationContext.GetService(typeof(IConfiguration)) as IConfiguration;
        var allowInsecureOptions =
            (environment?.IsDevelopment() ?? false) ||
            (configuration?.GetValue("Sandbox:AllowInsecureOptions", defaultValue: false) ?? false);

        foreach (var (key, optionValue) in options)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxOptionKeyLength)
            {
                return ValidationResultHelper.CreateError($"Option key '{key}' is invalid or too long.", validationContext);
            }

            if (optionValue is not null && optionValue.Length > MaxOptionValueLength)
            {
                return ValidationResultHelper.CreateError($"Option value for '{key}' exceeds {MaxOptionValueLength} characters.", validationContext);
            }

            if (AllowedOptionKeys.Contains(key))
            {
                if (!TryValidateAllowedOptionValue(key, optionValue, out var valueError))
                {
                    return ValidationResultHelper.CreateError(valueError!, validationContext);
                }

                continue;
            }

            if (InsecureDevOnlyOptionKeys.Contains(key))
            {
                if (!allowInsecureOptions)
                {
                    return ValidationResultHelper.CreateError(
                        $"Option '{key}' is disabled outside Development unless Sandbox:AllowInsecureOptions=true.",
                        validationContext);
                }

                continue;
            }

            return ValidationResultHelper.CreateError($"Option key '{key}' is not allowed.", validationContext);
        }

        return ValidationResult.Success;
    }

    private static bool TryValidateAllowedOptionValue(string key, string? value, out string? error)
    {
        error = null;
        var trimmed = value?.Trim() ?? string.Empty;

        switch (key)
        {
            case "agy.model":
                if (trimmed.Length == 0 || trimmed.Length > 128 || !char.IsAsciiLetterOrDigit(trimmed[0]) ||
                    trimmed.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '/' or '-')))
                {
                    error = "Option 'agy.model' must start with an alphanumeric character and contain only [a-zA-Z0-9._:/-].";
                    return false;
                }

                return true;

            case "agy.effort":
                if (!AllowedAgyEfforts.Contains(trimmed))
                {
                    error = "Option 'agy.effort' must be one of: none, low, medium, high, xhigh, max.";
                    return false;
                }

                return true;

            case "agy.mode":
                if (!AllowedAgyModes.Contains(trimmed))
                {
                    error = "Option 'agy.mode' must be one of: accept-edits, auto, plan.";
                    return false;
                }

                return true;

            default:
                return true;
        }
    }
}
