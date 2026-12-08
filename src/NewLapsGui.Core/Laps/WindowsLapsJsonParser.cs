using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace NewLapsGui.Core.Laps;

/// <summary>
/// Parses the Windows LAPS JSON payload (<c>{"n":"account","t":"hex","p":"password"}</c>)
/// produced either directly by <c>msLAPS-Password</c> or after DPAPI-NG decryption of
/// <c>msLAPS-EncryptedPassword</c>. Diagnostics never echo the JSON content.
/// </summary>
public sealed class WindowsLapsJsonParser : IWindowsLapsJsonParser
{
    private const string AccountField = "n";
    private const string PasswordField = "p";

    /// <summary>Maximum accepted JSON length, checked before deserialization.</summary>
    public const int MaxJsonLength = 64 * 1024;

    public Result<LapsCredential> Parse(string cleartextJson)
    {
        if (string.IsNullOrWhiteSpace(cleartextJson))
        {
            return Result<LapsCredential>.Failure(LapsErrorCode.Unknown, "Empty Windows LAPS JSON.");
        }

        if (cleartextJson.Length > MaxJsonLength)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.Unknown, "Windows LAPS JSON exceeds the maximum length.");
        }

        try
        {
            var serializer = new JavaScriptSerializer
            {
                MaxJsonLength = MaxJsonLength,
                RecursionLimit = 16,
            };
            Dictionary<string, object>? map =
                serializer.Deserialize<Dictionary<string, object>>(cleartextJson);

            if (map is null
                || !map.TryGetValue(AccountField, out object? accountValue) || accountValue is not string account
                || string.IsNullOrWhiteSpace(account)
                || !map.TryGetValue(PasswordField, out object? passwordValue) || passwordValue is not string password
                || string.IsNullOrWhiteSpace(password))
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.Unknown, "Windows LAPS JSON is missing the expected account/password fields.");
            }

            return Result<LapsCredential>.Success(new LapsCredential(account, password));
        }
        catch (Exception)
        {
            return Result<LapsCredential>.Failure(LapsErrorCode.Unknown, "Malformed Windows LAPS JSON.");
        }
    }
}
