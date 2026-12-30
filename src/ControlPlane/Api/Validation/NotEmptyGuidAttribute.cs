using System.ComponentModel.DataAnnotations;

namespace ControlPlane.Api.Validation;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class NotEmptyGuidAttribute : ValidationAttribute
{
    public NotEmptyGuidAttribute()
        : base("The {0} field must be a non-empty GUID.")
    {
    }

    public override bool IsValid(object? value) =>
        value is null || (value is Guid guid && guid != Guid.Empty);
}
