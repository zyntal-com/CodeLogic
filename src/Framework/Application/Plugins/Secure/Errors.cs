using System.Text.Json;
using System.Text.RegularExpressions;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>A call across the sandbox boundary failed. <see cref="Error"/> says why.
/// A refused permission is an <see cref="UnauthorizedAccessException"/> instead.</summary>
public sealed class SandboxException(Error error) : Exception(error.Message)
{
    /// <summary>The kind, stable code and message of the failure.</summary>
    public Error Error { get; } = error;
}

/// <summary>Stable codes for failures of the sandbox itself. Commands add their own.</summary>
public static class SandboxErrors
{
    /// <summary>No answer within the deadline.</summary>
    public const string Timeout = "plugin.timeout";
    /// <summary>The caller cancelled.</summary>
    public const string Cancelled = "plugin.cancelled";
    /// <summary>Too much unfinished or too frequent work.</summary>
    public const string Busy = "plugin.busy";
    /// <summary>A malformed or oversized request.</summary>
    public const string Invalid = "plugin.invalid_request";
    /// <summary>No stored item with that name.</summary>
    public const string StorageMissing = "plugin.storage_missing";
    /// <summary>The storage limit would be exceeded.</summary>
    public const string StorageFull = "plugin.storage_full";
    /// <summary>The web request failed before a response was received.</summary>
    public const string Http = "plugin.http_failed";
}

/// <summary>An error as it crosses the boundary. Details and inner errors stay on the side where they happened.</summary>
internal sealed partial record RemoteError(string Kind, string Code, string Message)
{
    internal static RemoteError From(Error error) => new(error switch
    {
        NotFoundError => "not_found",
        ValidationError => "validation",
        UnauthorizedError => "unauthorized",
        ConflictError => "conflict",
        TimeoutError => "timeout",
        UnavailableError => "unavailable",
        InternalError => "internal"
    }, error.Code, error.Message);

    /// <summary>Exception messages can hold paths or secrets, so only known failures keep their text.</summary>
    internal static RemoteError From(Exception exception) => From(exception switch
    {
        SandboxException known => known.Error,
        ResultFailedException { Error: { } error } => error,
        UnauthorizedAccessException => Error.Unauthorized(PluginErrors.Denied, "Access denied."),
        OperationCanceledException => Error.Unavailable(SandboxErrors.Cancelled, "Cancelled."),
        FileNotFoundException => Error.NotFound(SandboxErrors.StorageMissing, "Not found."),
        InvalidDataException or JsonException => Error.Validation(SandboxErrors.Invalid, "Invalid request."),
        HttpRequestException => Error.Unavailable(SandboxErrors.Http, "The web request failed."),
        _ => Error.Internal(PluginErrors.Failed, "Handler failed.")
    });

    /// <summary>The other side wrote this, so its text is bounded and cleaned.</summary>
    internal Error Restore()
    {
        string code = Code is { Length: <= 80 } && SafeCode().IsMatch(Code) ? Code : PluginErrors.Failed;
        string message = new([.. (Message ?? "").Take(300).Select(c => char.IsControl(c) ? ' ' : c)]);
        return Kind switch
        {
            "not_found" => Error.NotFound(code, message),
            "validation" => Error.Validation(code, message),
            "unauthorized" => Error.Unauthorized(code, message),
            "conflict" => Error.Conflict(code, message),
            "timeout" => Error.Timeout(code, message),
            "unavailable" => Error.Unavailable(code, message),
            _ => Error.Internal(code, message)
        };
    }

    [GeneratedRegex(@"\A[a-z0-9_.-]+\z")]
    private static partial Regex SafeCode();
}

internal static class ResultExtensions
{
    internal static T OrThrow<T>(this Result<T> result) => result.IsSuccess ? result.ValueOrThrow()
        : throw (result.Error is UnauthorizedError denied ? new UnauthorizedAccessException(denied.Message) : new SandboxException(result.Error!));
}
