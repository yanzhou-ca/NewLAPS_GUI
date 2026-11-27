namespace NewLapsGui.Core.Laps;

/// <summary>
/// The orchestration core (detailed-design §7). Pure logic over <see cref="IDirectoryService"/>,
/// <see cref="ILapsDecryptor"/>, and <see cref="IWindowsLapsJsonParser"/>: find the computer,
/// choose the password source by precedence, resolve the credential + expiration, and delegate
/// rotation. Expected upstream failures are propagated unchanged (never thrown).
/// </summary>
public sealed class LapsService : ILapsService
{
    /// <summary>Below this many characters a prefix matches too many unrelated computers to be
    /// useful as a "did you mean" hint, so the service short-circuits without touching the
    /// directory.</summary>
    private const int MinSuggestionPrefixLength = 3;
    private const int MaxLegacyPasswordLength = 256;

    /// <summary>The service fetches one extra name beyond what the UI displays so the caller can
    /// tell whether the list was truncated (and append "…" to invite the user to narrow).</summary>
    public const int MaxSuggestionFetch = 6;

    /// <summary>The <c>userAccountControl</c> flag that marks an account disabled
    /// (UF_ACCOUNTDISABLE).</summary>
    private const long UserAccountControlDisabledFlag = 0x2;

    private readonly IDirectoryService _directory;
    private readonly ILapsDecryptor _decryptor;
    private readonly IWindowsLapsJsonParser _jsonParser;

    public LapsService(
        IDirectoryService directory,
        ILapsDecryptor decryptor,
        IWindowsLapsJsonParser jsonParser)
        => (_directory, _decryptor, _jsonParser) = (directory, decryptor, jsonParser);

    public Result<DomainInfo> GetCurrentDomain() => _directory.DetectCurrentDomain();

    public async Task<Result<LapsPasswordInfo>> GetPasswordAsync(
        string shortHostName, CancellationToken ct = default)
    {
        Result<ComputerLapsAttributes> find = await _directory.FindComputerAsync(shortHostName, ct);
        if (!find.IsSuccess)
        {
            return Result<LapsPasswordInfo>.Failure(find.ErrorCode, find.Diagnostic);
        }

        ComputerLapsAttributes attrs = find.Value!;

        // Source precedence (proposal §6.3): Windows encrypted > Windows cleartext > Legacy.
        LapsSource source;
        if (attrs.HasWindowsEncryptedPassword)
        {
            source = LapsSource.WindowsLapsEncrypted;
        }
        else if (attrs.WindowsCleartextJson is not null)
        {
            source = LapsSource.WindowsLapsCleartext;
        }
        else if (attrs.LegacyPassword is not null)
        {
            source = LapsSource.LegacyLapsCleartext;
        }
        else
        {
            // The LAPS password attributes are confidential: without read permission AD omits
            // them silently (no error is returned). But the expiration attributes are not
            // confidential and are readable by default, so their presence proves LAPS has
            // managed this machine. Distinguish "never enrolled / policy not applied" (nothing
            // at all) from "managed but no readable password" (expiration present, password
            // attribute omitted or removed).
            bool anyExpiration =
                attrs.LegacyExpirationFileTime.HasValue ||
                attrs.WindowsExpirationFileTime.HasValue;
            return Result<LapsPasswordInfo>.Failure(
                anyExpiration ? LapsErrorCode.LapsPasswordNotVisible : LapsErrorCode.NoLapsPassword);
        }

        // Resolve the credential (account + password) for the chosen source.
        LapsCredential cred;
        switch (source)
        {
            case LapsSource.WindowsLapsEncrypted:
            {
                Result<LapsCredential> decrypted = await _decryptor.GetDecryptedPasswordAsync(
                    attrs.DistinguishedName, ct);
                if (!decrypted.IsSuccess)
                {
                    return Result<LapsPasswordInfo>.Failure(decrypted.ErrorCode, decrypted.Diagnostic);
                }

                cred = decrypted.Value!;
                break;
            }

            case LapsSource.WindowsLapsCleartext:
            {
                Result<LapsCredential> parsed = _jsonParser.Parse(attrs.WindowsCleartextJson!);
                if (!parsed.IsSuccess)
                {
                    return Result<LapsPasswordInfo>.Failure(parsed.ErrorCode, parsed.Diagnostic);
                }

                cred = parsed.Value!;
                break;
            }

            default: // LapsSource.LegacyLapsCleartext — account is always the built-in Administrator.
            {
                string legacyPassword = attrs.LegacyPassword!;
                if (string.IsNullOrWhiteSpace(legacyPassword) || legacyPassword.Length > MaxLegacyPasswordLength)
                {
                    return Result<LapsPasswordInfo>.Failure(
                        LapsErrorCode.Unknown,
                        "The Legacy LAPS password is blank or exceeds the maximum supported length.");
                }

                cred = new LapsCredential("Administrator", legacyPassword);
                break;
            }
        }

        // The encrypted cmdlet resolves the credential and expiration together. Prefer that
        // timestamp; only legacy cmdlet output without it falls back to the LDAP attribute.
        long? rawExpirationFileTime = source == LapsSource.LegacyLapsCleartext
            ? attrs.LegacyExpirationFileTime
            : attrs.WindowsExpirationFileTime;
        DateTimeOffset? expiration = source switch
        {
            LapsSource.LegacyLapsCleartext =>
                FileTimeConverter.FromFileTime(attrs.LegacyExpirationFileTime),
            LapsSource.WindowsLapsEncrypted =>
                cred.ExpirationTime ?? FileTimeConverter.FromFileTime(attrs.WindowsExpirationFileTime),
            _ => FileTimeConverter.FromFileTime(attrs.WindowsExpirationFileTime),
        };
        // A timestamp supplied by the decryptor is already validated. Otherwise, only a valid raw
        // FILETIME (including the never-expires sentinel) proves that the null expiration is known.
        bool isExpirationKnown = expiration is not null
            || FileTimeConverter.IsValidFileTime(rawExpirationFileTime);

        // General computer context for the result card. lastLogonTimestamp is replicated with a
        // ~14-day lag, so LastLogonTime is an approximation the UI labels as such; the disabled
        // bit is read from userAccountControl.
        var context = new ComputerContext(
            attrs.OperatingSystem,
            attrs.OperatingSystemVersion,
            FileTimeConverter.FromFileTime(attrs.LastLogonFileTime),
            attrs.UserAccountControl.HasValue
                && (attrs.UserAccountControl.Value & UserAccountControlDisabledFlag) != 0,
            FileTimeConverter.IsValidFileTime(attrs.LastLogonFileTime),
            attrs.UserAccountControl.HasValue);

        return Result<LapsPasswordInfo>.Success(new LapsPasswordInfo(
            attrs.ComputerName,
            attrs.DistinguishedName,
            cred.AccountName,
            cred.Password,
            expiration,
            source,
            context,
            isExpirationKnown));
    }

    public Task<Result> RotatePasswordAsync(LapsPasswordInfo current, CancellationToken ct = default)
        => _directory.MarkPasswordExpiredAsync(current.ComputerDistinguishedName, current.Source, ct);

    public Task<Result<IReadOnlyList<string>>> SuggestComputerNamesAsync(
        string shortHostName, CancellationToken ct = default)
    {
        // Short prefixes produce noise (a 1–2 char prefix matches too many unrelated computers);
        // don't bother the directory for them — return an empty list synchronously.
        string prefix = (shortHostName ?? string.Empty).Trim();
        if (prefix.Length < MinSuggestionPrefixLength)
        {
            return Task.FromResult(Result<IReadOnlyList<string>>.Success(Array.Empty<string>()));
        }

        return _directory.FindSimilarComputerNamesAsync(prefix, MaxSuggestionFetch, ct);
    }
}
