namespace NewLapsGui.Core;

/// <summary>
/// Outcome of an operation with no return value (e.g., rotation). Expected failures are
/// returned as <see cref="Failure"/> with a <see cref="LapsErrorCode"/>, never thrown
/// (detailed-design §2.1 / §4.1). <see cref="Diagnostic"/> is developer-facing only.
/// </summary>
public sealed class Result
{
    public bool IsSuccess { get; }
    public LapsErrorCode ErrorCode { get; }

    /// <summary>Developer-facing detail; never shown raw to users.</summary>
    public string? Diagnostic { get; }

    private Result(bool ok, LapsErrorCode code, string? diag)
        => (IsSuccess, ErrorCode, Diagnostic) = (ok, code, diag);

    public static Result Success() => new(true, LapsErrorCode.None, null);

    public static Result Failure(LapsErrorCode code, string? diagnostic = null)
        => new(false, code, diagnostic);
}

/// <summary>
/// Outcome of an operation that yields a value on success. <see cref="Value"/> is populated
/// only when <see cref="IsSuccess"/> is <c>true</c>.
/// </summary>
public sealed class Result<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public LapsErrorCode ErrorCode { get; }

    /// <summary>Developer-facing detail; never shown raw to users.</summary>
    public string? Diagnostic { get; }

    private Result(bool ok, T? value, LapsErrorCode code, string? diag)
        => (IsSuccess, Value, ErrorCode, Diagnostic) = (ok, value, code, diag);

    public static Result<T> Success(T value) => new(true, value, LapsErrorCode.None, null);

    public static Result<T> Failure(LapsErrorCode code, string? diagnostic = null)
        => new(false, default, code, diagnostic);
}
