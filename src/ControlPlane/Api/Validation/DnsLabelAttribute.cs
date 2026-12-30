using System.ComponentModel.DataAnnotations;
using ControlPlane.Orchestration;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class DnsLabelAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        var raw = value as string;
        var trimmed = raw?.Trim() ?? string.Empty;
        var memberName = validationContext.MemberName is { Length: > 0 } m ? m : "name";

        try
        {
            SandboxResourceNames.ValidateDnsLabel(trimmed, memberName);
            return ValidationResult.Success;
        }
        catch (ArgumentException)
        {
            return ValidationResultHelper.CreateError(
                $"Value '{trimmed}' is not a valid Kubernetes DNS-1123 label.",
                validationContext);
        }
    }
}
