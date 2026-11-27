using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace NewLapsGui.Core.Laps;

/// <summary>
/// Parses the <c>msLAPS-Password</c> cleartext JSON into a <see cref="LapsCredential"/>
/// (detailed-design §7.3). The concrete field names live in one place so a format change is a
/// one-line edit; the update timestamp is ignored (expiration comes from the separate
/// <c>msLAPS-PasswordExpirationTime</c> attribute). Malformed JSON maps to
/// <see cref="LapsErrorCode.Unknown"/>. Diagnostics never echo the JSON content (no secrets).
/// Uses the in-box <see cref="JavaScriptSerializer"/> (no third-party JSON dependency).
/// </summary>
public sealed class WindowsLapsJsonParser : IWindowsLapsJsonParser
{
    // Windows LAPS msLAPS-Password JSON shape (Microsoft documented format):
    //   { "n": "<account>", "t": "<FILETIME hex, ignored>", "p": "<password>" }
    private const string AccountField = "n";
    private const string PasswordField = "p";

    /// <summary>Maximum accepted cleartext JSON length, checked before validation or deserialization.</summary>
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
            UniqueMemberJsonValidator.Validate(cleartextJson);
            Dictionary<string, object>? map =
                new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(cleartextJson);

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
            // Invalid JSON throws ArgumentException/InvalidOperationException. Do not include the
            // message: it can echo the input, which is secret-bearing (proposal §9).
            return Result<LapsCredential>.Failure(LapsErrorCode.Unknown, "Malformed Windows LAPS JSON.");
        }
    }
}
