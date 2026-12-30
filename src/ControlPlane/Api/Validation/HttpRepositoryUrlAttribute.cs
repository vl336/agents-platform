using System.ComponentModel.DataAnnotations;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class HttpRepositoryUrlAttribute : ValidationAttribute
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
                $"{validationContext.DisplayName} must be an absolute http:// or https:// URL.",
                validationContext);
        }

        var repoUrl = str.Trim();
        if (!Uri.TryCreate(repoUrl, UriKind.Absolute, out var repoUri) ||
            (repoUri.Scheme != Uri.UriSchemeHttp && repoUri.Scheme != Uri.UriSchemeHttps))
        {
            return ValidationResultHelper.CreateError(
                $"{validationContext.DisplayName} must be an absolute http:// or https:// URL.",
                validationContext);
        }

        if (!string.IsNullOrEmpty(repoUri.UserInfo))
        {
            return ValidationResultHelper.CreateError(
                $"{validationContext.DisplayName} must not contain embedded credentials.",
                validationContext);
        }

        return ValidationResult.Success;
    }
}
