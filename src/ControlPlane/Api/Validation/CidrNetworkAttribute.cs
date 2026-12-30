using System.ComponentModel.DataAnnotations;
using System.Net;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class CidrNetworkAttribute : ValidationAttribute
{
    public const int MaxLength = 64;

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is null || (value is string raw && string.IsNullOrWhiteSpace(raw)))
        {
            return ValidationResult.Success;
        }

        if (value is not string str)
        {
            return ValidationResultHelper.CreateError($"{validationContext.DisplayName} is not a valid CIDR network.", validationContext);
        }

        var trimmed = str.Trim();
        if (trimmed.Length > MaxLength || !IPNetwork.TryParse(trimmed, out _))
        {
            return ValidationResultHelper.CreateError($"{validationContext.DisplayName} '{trimmed}' is not a valid CIDR network.", validationContext);
        }

        return ValidationResult.Success;
    }
}
