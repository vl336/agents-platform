using System.ComponentModel.DataAnnotations;

namespace ControlPlane.Api.Validation;

internal static class ValidationResultHelper
{
    public static ValidationResult CreateError(string message, ValidationContext context) =>
        context.MemberName is { Length: > 0 } member
            ? new ValidationResult(message, [member])
            : new ValidationResult(message);
}
