# NewLAPS GUI (v4.0.0)

A tiny, no-install Windows desktop tool for frontline Helpdesk staff to retrieve and expire the **local administrator password** of a domain-joined Windows computer from on-premises **Active Directory** — supporting **Legacy LAPS**, **Windows LAPS (cleartext)**, and **Windows LAPS (encrypted)** with zero entered or persisted credentials.

<p align="center"><img src="docs/images/screenshot.png" width="604" alt="NewLAPS GUI 4.0.0 showing a sample Windows LAPS (encrypted) result for PC001 in the CORP.LOCAL domain"></p>

<p align="center"><sub>Sample data. Release history: <a href="CHANGELOG.md">CHANGELOG.md</a></sub></p>

## Architecture (6 Independent Modules)

1. **DirectoryAccess (`LdapDirectoryService`)** — `NetGetJoinInformation` domain check, cached `defaultNamingContext`, LDAPv3 signing + SASL sealing, RFC 4515 escaping, single-trip attribute + raw `msLAPS-EncryptedPassword` fetch, prefix suggestions, and expiration modify.
2. **LapsResolver (`LapsService` + `NativeDpapiNgDecryptor` + `WindowsLapsJsonParser`)** — precedence (`Windows encrypted > Windows cleartext > Legacy`), in-process `ncrypt.dll!NCryptUnprotectSecret` decryption with 16-byte header check and native buffer zeroing (no PowerShell child process, no second AD round-trip).
3. **SecureClipboard (`ClipboardService`)** — single `OpenClipboard` transaction setting `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory = 0`, `CanUploadToCloudClipboard = 0`, and `CF_UNICODETEXT`; 30-second auto-clear guarded by `GetClipboardSequenceNumber()`.
4. **RdpLauncher (`WindowsRdpConnector` + `RdpSessionTarget` + `TcpRdpPortProbe`)** — safe host/account allow-list, 2-second TCP 3389 preflight before copying, and absolute `%SystemRoot%\System32\mstsc.exe /v:<host> /prompt` with no Credential Manager writes; the only registry write is the per-server `UsernameHint`, restored when mstsc exits.
5. **HelpdeskUi (`MainWindow` + `MainViewModel`)** — disambiguating monospace password font (slashed zero), tri-state metadata (expiration, last logon, disabled account alert), destructive rotation confirmation, and 1-second bounded shutdown cleanup.
6. **BuildAndVerify (`build.ps1` + `scripts/smoke-ad.ps1`)** — zero-warning Release build, lean offline unit tests, and domain-joined end-to-end smoke verification.

## Requirements & Permissions

- **Windows 10 1903+ or Windows 11**, domain-joined, with in-box **.NET Framework 4.8**.
- Runs strictly as the currently logged-on Windows user:

| Action | Required AD Permission |
|---|---|
| Read cleartext LAPS password | Read access to the computer's LAPS password attribute |
| Decrypt encrypted Windows LAPS | Authorized decryptor group membership + read access |
| Expire password now | Write access to the computer's LAPS expiration attribute |

## Build & Verify

```powershell
# Build Release (warnings-as-errors), run unit tests, publish, and zip to dist/
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Domain-joined end-to-end smoke test (optionally compare with Get-LapsADPassword)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\smoke-ad.ps1 -ComputerName PC001 -ComparePowerShell
```

## Scope

Intentionally out of scope: cross-domain/forest search, bulk operations, file export, password history, and DSRM passwords. Licensed under **MIT** (see `LICENSE`).
