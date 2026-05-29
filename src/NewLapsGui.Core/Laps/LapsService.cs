namespace NewLapsGui.Core.Laps;

/// <summary>
/// The orchestration core (detailed-design §7). Pure logic over <see cref="IDirectoryService"/>,
/// <see cref="ILapsDecryptor"/>, and <see cref="IWindowsLapsJsonParser"/>: find the computer,
/// choose the password source by precedence, resolve the credential + expiration, and delegate
/// rotation. Expected upstream failures are propagated unchanged (never thrown).
/// </summary>
public sealed class LapsService : ILapsService
{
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
            return Result<LapsPasswordInfo>.Failure(LapsErrorCode.NoLapsPassword);
        }

        // Resolve the credential (account + password) for the chosen source.
        LapsCredential cred;
        switch (source)
        {
            case LapsSource.WindowsLapsEncrypted:
            {
                Result<LapsCredential> decrypted = await _decryptor.GetDecryptedPasswordAsync(shortHostName, ct);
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
                cred = new LapsCredential("Administrator", attrs.LegacyPassword!);
                break;
        }

        // Expiration comes from the attribute that matches the chosen source.
        DateTimeOffset? expiration = source == LapsSource.LegacyLapsCleartext
            ? FileTimeConverter.FromFileTime(attrs.LegacyExpirationFileTime)
            : FileTimeConverter.FromFileTime(attrs.WindowsExpirationFileTime);

        return Result<LapsPasswordInfo>.Success(new LapsPasswordInfo(
            attrs.ComputerName,
            attrs.DistinguishedName,
            cred.AccountName,
            cred.Password,
            expiration,
            source));
    }

    public Task<Result> RotatePasswordAsync(LapsPasswordInfo current, CancellationToken ct = default)
        => _directory.MarkPasswordExpiredAsync(current.ComputerDistinguishedName, current.Source, ct);
}
