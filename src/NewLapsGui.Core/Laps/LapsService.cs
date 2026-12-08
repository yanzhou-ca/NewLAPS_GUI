namespace NewLapsGui.Core.Laps;

/// <summary>
/// M2 orchestration core: pure policy over <see cref="IDirectoryService"/>,
/// <see cref="ILapsDecryptor"/>, and <see cref="IWindowsLapsJsonParser"/>.
/// Finds the computer, picks source by precedence (Windows encrypted > Windows cleartext > Legacy),
/// resolves credential and tri-state metadata, and delegates rotation.
/// </summary>
public sealed class LapsService : ILapsService
{
    private const int MinSuggestionPrefixLength = 3;
    private const int MaxLegacyPasswordLength = 256;
    public const int MaxSuggestionFetch = 6;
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
        Result<ComputerLapsAttributes> find = await _directory.FindComputerAsync(shortHostName, ct)
            .ConfigureAwait(false);
        if (!find.IsSuccess)
        {
            return Result<LapsPasswordInfo>.Failure(find.ErrorCode, find.Diagnostic);
        }

        ComputerLapsAttributes attrs = find.Value!;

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
            bool anyExpiration =
                attrs.LegacyExpirationFileTime.HasValue ||
                attrs.WindowsExpirationFileTime.HasValue;
            return Result<LapsPasswordInfo>.Failure(
                anyExpiration ? LapsErrorCode.LapsPasswordNotVisible : LapsErrorCode.NoLapsPassword);
        }

        LapsCredential cred;
        switch (source)
        {
            case LapsSource.WindowsLapsEncrypted:
            {
                Result<LapsCredential> decrypted = await _decryptor.DecryptAsync(
                    attrs.EncryptedPasswordBlob!, ct).ConfigureAwait(false);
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

            default: // LegacyLapsCleartext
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
        bool isExpirationKnown = expiration is not null
            || FileTimeConverter.IsValidFileTime(rawExpirationFileTime);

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
        string prefix = (shortHostName ?? string.Empty).Trim();
        if (prefix.Length < MinSuggestionPrefixLength)
        {
            return Task.FromResult(Result<IReadOnlyList<string>>.Success(Array.Empty<string>()));
        }

        return _directory.FindSimilarComputerNamesAsync(prefix, MaxSuggestionFetch, ct);
    }
}
