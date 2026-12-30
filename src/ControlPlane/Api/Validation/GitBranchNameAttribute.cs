using System.ComponentModel.DataAnnotations;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class GitBranchNameAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null || (value is string raw && string.IsNullOrWhiteSpace(raw)))
        {
            return ValidationResult.Success;
        }

        if (value is not string str)
        {
            return ValidationResultHelper.CreateError(
                $"{validationContext.DisplayName} is not a valid git branch name.",
                validationContext);
        }

        var branchName = str.Trim();
        if (!IsValidBranchName(branchName))
        {
            return ValidationResultHelper.CreateError(
                $"{validationContext.DisplayName} '{branchName}' is not a valid git branch name.",
                validationContext);
        }

        return ValidationResult.Success;
    }

    private static bool IsValidBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
            branchName == "@" ||
            branchName.StartsWith('-') ||
            branchName.StartsWith('/') ||
            branchName.EndsWith('/') ||
            branchName.EndsWith('.') ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("//", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in branchName)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                return false;
            }
        }

        foreach (var segment in branchName.Split('/'))
        {
            if (segment.Length == 0 ||
                segment.StartsWith('.') ||
                segment.EndsWith(".lock", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
