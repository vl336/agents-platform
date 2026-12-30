using System.ComponentModel.DataAnnotations;
using ControlPlane.Api.Validation;
using Shared.Protocol;

namespace ControlPlane.Api;

public sealed record CreateTaskRequest(
    [property: Required(AllowEmptyStrings = false)]
    [property: StringLength(200)]
    string Title,

    [property: Required(AllowEmptyStrings = false)]
    string Prompt,

    [property: Required(AllowEmptyStrings = false)]
    [property: StringLength(500)]
    [property: HttpRepositoryUrl]
    string RepositoryUrl,

    [property: Required(AllowEmptyStrings = false)]
    [property: StringLength(200)]
    [property: GitBranchName]
    string BranchName,

    string? ProxyProfile = null,

    [property: EnumDataType(typeof(HarnessType))]
    HarnessType HarnessType = HarnessType.Mock,

    [property: TaskOptions]
    Dictionary<string, string>? Options = null);

public sealed record SendMessageRequest(
    [property: Required(AllowEmptyStrings = false)]
    string Content);

public sealed record SubmitAuthCodeRequest(
    [property: NotEmptyGuid]
    Guid RequestId,

    [property: Required(AllowEmptyStrings = false)]
    string Code);

public sealed record CancelTaskRequest(string? Reason = null);
