# NewLAPS GUI — Technical Overview

This document explains how NewLAPS GUI is built: the technology stack, how it talks to Active
Directory, how it decrypts passwords, its internal architecture, the error model, and the
security/privacy guarantees. It reflects the **as-built** application.

---

## 1. What it is

A single-window Windows desktop tool that retrieves and force-rotates the **local
administrator password** of a domain-joined Windows computer from **on-premises Active
Directory**, and can launch a **Remote Desktop session using the retrieved credential**. It
supports both **Legacy LAPS** (`ms-Mcs-AdmPwd`) and **Windows LAPS** (`msLAPS-*`), in
**cleartext** and **encrypted** form, and acts entirely as the **current logged-on Windows
user** — it never prompts for or stores credentials of its own. DSRM passwords are out of scope.

---

## 2. Technology stack

| Concern | Choice |
|---|---|
| Language | C# (nullable reference types on; warnings-as-errors) |
| Runtime | **.NET Framework 4.8**, framework-dependent — no runtime is bundled |
| UI framework | **WPF** with a hand-styled Fluent 2 theme (no UI/control library) |
| MVVM | A tiny hand-rolled `ObservableObject` + `RelayCommand`/`AsyncRelayCommand` (no MVVM library) |
| Directory access | LDAP via **`System.DirectoryServices.Protocols`** (in-box) |
| Encrypted decryption | In-box **Windows LAPS** PowerShell module, invoked through absolute in-box `powershell.exe` |
| Remote Desktop connect | Preflight + clipboard password handoff + transactional per-server `UsernameHint` + absolute in-box **`mstsc.exe /prompt`** |
| JSON | In-box `System.Web.Script.Serialization.JavaScriptSerializer`, preceded by a duplicate-member/depth validator |
| Tests | xUnit + NSubstitute; coverage via coverlet.msbuild |
| Distribution | No-install, framework-dependent — exe + config + 2 DLLs (~215 KiB unpacked) |

**Why .NET Framework 4.8 / WPF?** The runtime is supplied by Windows, so the deliverable is a
small four-file folder rather than a self-contained bundle, and needs no installer. Every
runtime dependency is an in-box framework assembly; nothing third-party ships with the app.

---

## 3. Solution architecture

Four projects with a strictly **one-directional** dependency graph:

```
NewLapsGui.Core            (contracts + orchestration logic; no platform I/O)
        ▲          ▲
        │          │
NewLapsGui.Infrastructure  (LDAP + PowerShell + RDP implementations of Core interfaces)
        ▲
        │
NewLapsGui.App             (WPF: View, ViewModel, UI services, composition root)

NewLapsGui.Tests           (xUnit unit tests; references Core, Infrastructure, App)
```

- **`NewLapsGui.Core`** — contracts (DTOs, enums, `Result`/`Result<T>`, the five interfaces),
  the orchestrating **`LapsService`**, the **`WindowsLapsJsonParser`**, the duplicate-member JSON
  validator, and pure helpers (`LdapFilterEscaper`, `FileTimeConverter`). No LDAP, PowerShell, or
  UI references; this is where the testable policy lives.
- **`NewLapsGui.Infrastructure`** — I/O implementations: `LdapDirectoryService`,
  `WindowsLapsPowerShellDecryptor` and its bounded process runner/Job Object, `TcpRdpPortProbe`,
  `TerminalServerClientState`, and `WindowsRdpConnector`.
- **`NewLapsGui.App`** — the WPF app: `MainWindow` (View, binding only), `MainViewModel` (UI
  behaviour), WPF UI services (`ClipboardService`, `DialogService`, `DelayScheduler`),
  `StatusMessages`, formatters, the Fluent theme, and the **composition root**.
- **`NewLapsGui.Tests`** — unit tests for logic and UI state, plus separately tagged Windows
  integration tests for native clipboard/process behavior and optional live AD/LAPS behavior.

### Dependency inversion

The five Core contracts are:

| Interface | Responsibility | Concrete implementation |
|---|---|---|
| `IDirectoryService` | Detect domain, find a computer/suggestions, write the expiration attribute | `LdapDirectoryService` (Infrastructure) |
| `ILapsDecryptor` | Retrieve + decrypt an encrypted Windows LAPS password for an exact DN | `WindowsLapsPowerShellDecryptor` (Infrastructure) |
| `IWindowsLapsJsonParser` | Parse the `msLAPS-Password` cleartext JSON | `WindowsLapsJsonParser` (Core) |
| `ILapsService` | Orchestrate the above into a result | `LapsService` (Core) |
| `IRdpConnectService` | Side-effect-free preflight, username-hint launch, session cleanup | `WindowsRdpConnector` (Infrastructure) |

The concrete types are wired once, in `App.OnStartup`. Core policy and the ViewModel depend on
abstractions, while the composition root owns platform construction.

---

## 4. Request & data flow

### Query (retrieve a password)

```
MainWindow → MainViewModel.QueryCommand
  → ILapsService.GetPasswordAsync(host)
      → IDirectoryService.FindComputerAsync(host)          [LDAP, current user]
          reads the LAPS/context attributes + exact DN
      → choose source by precedence (see §6)
      → resolve the credential:
          • encrypted  → ILapsDecryptor.GetDecryptedPasswordAsync(exactDn)
          • cleartext  → IWindowsLapsJsonParser.Parse(json)
          • legacy     → account "Administrator" + the raw attribute value
      → resolve expiration and computer-context tri-state
  ← Result<LapsPasswordInfo>
MainViewModel updates bound state → the View shows the password + metadata (or a status error).
```

### Rotate (force a password change)

```
MainViewModel.RotateCommand → snapshot the displayed target
  → IDialogService.ConfirmAsync (must be confirmed)
  → ILapsService.RotatePasswordAsync(snapshottedTarget)
      → IDirectoryService.MarkPasswordExpiredAsync(exactDn, source)   [LDAP modify]
  ← Result
On success: invalidate/clear any app-owned clipboard copy, mask and clear the old credential,
hide the old result, and require a new query. A post-send timeout, connection loss, or cancellation
returns `RotationOutcomeUnknown`; the App conservatively performs the same credential/clipboard
invalidation and warns that the directory outcome must be checked with a new query.
```

Rotation **only marks the password expired in AD** — the client changes it on its next LAPS /
Group Policy refresh. The tool never contacts the target computer. A successful rotation does
not leave the old credential available for Copy, Remote Desktop, or another rotation. After the
client rotates, re-running the query retrieves the new password and expiration; no password
history is read or stored.

### RDP connect (preflight before copy)

```
MainWindow → MainViewModel.ConnectCommand
  → snapshot the displayed computer, account, and password
  → IRdpConnectService.PreflightAsync(computer, account)
      → validate safe host/local-account names
      → probe TCP 3389 (availability only; no DNS result is pinned)
      → resolve and verify the absolute in-box mstsc.exe path
      → no registry or clipboard side effects
  → copy the password with the 30-second ownership-tracked lifecycle
  → IRdpConnectService.LaunchAsync(validatedPreflight)
      → transactionally stage HKCU\...\Servers\<computer>\UsernameHint
      → launch <absolute-system-path>\mstsc.exe /v:<computer> /prompt
      → attach the client PID and track Process.Exited
  ← Result as soon as the client has launched, not when the session closes
```

A failed preflight or clipboard copy does not launch `mstsc`. Unsafe host/account names return
`RdpTargetInvalid`. `LaunchCore` observes cancellation after staging the hint and immediately
before process start; cancellation after start terminates the child, ends the hint session, and
throws `OperationCanceledException`. Any controlled `LaunchAsync` failure, cancellation, or
exception clears the exact app-owned clipboard copy immediately, with bounded cleanup retries.
On success, the normal 30-second clipboard lifecycle remains in force. One Core account formatter
brackets IPv6 literals for both the staged username and success instructions.

`/prompt` forces the Windows Security credential prompt even when saved credentials are
available. The connector receives only computer/account names — never the password — and writes
no Credential Manager entry. Existing saved credentials are left untouched, and the status tells
the user not to select **Remember me**. `ConnectAsync` remains a convenience preflight+launch API,
but the App uses the split methods so preflight completes before the clipboard write.

### Transactional RDP username-hint sessions

`TerminalServerClientState` serializes each user/server with a named mutex keyed by the user SID
and upper-cased server name (10-second acquisition bound). Under that mutex it:

- reconciles stale `NewLapsGuiSessions` records before a new launch;
- captures the original `UsernameHint` existence/value once for the first active session;
- creates a GUID session record containing staged hint, owner PID/start ticks, client PID/start
  ticks, creation ticks, and a `Complete` commit marker, then publishes the staged hint;
- rolls back a failed begin, and attaches client start ticks before publishing the client PID;
- on exit, reconciles phantom records, restores the newest remaining staged hint or the original
  value only if the current hint still belongs to the ending session, and preserves unrelated
  external changes.

A record is stale if its commit marker is missing; an attached client is gone, either recorded
owner/client start tick is nonpositive, or the client start time differs (PID reuse); or a pending
`ClientPid=0` record has a gone/start-time-mismatched owner or a launch lease older than 60 seconds.
Attachment requires positive captured owner/client identity before publishing `ClientPid`; failed
capture leaves `ClientPid=0` under the bounded lease. Failure to inspect a process is not treated as
proof that it exited. Cleanup is event-driven
from `mstsc`'s `Process.Exited`; there is **no parent `ProcessExit` hook**. Interrupted records are
reconciled on a later launch/end, and the hint contains no password.

---

## 5. Communicating with Active Directory (LDAP)

All directory access uses `System.DirectoryServices.Protocols.LdapConnection`.

- **Authentication** — `AuthType.Negotiate` (Kerberos/NTLM) with **no credentials passed**, so
  the connection runs as the current Windows logon identity. Nothing is prompted for or stored.
- **Transport protection** — LDAPv3 signing and SASL sealing are required before bind; the
  connection fails closed if they cannot be enabled. Bind/send callers have a 30-second deadline.
  .NET Framework 4.8 cannot guarantee abandoning a native LDAP request already in flight, so a
  canceled rotation that was already sent is reported as ambiguous, never as success.
- **Connecting** — a *serverless* bind lets the Windows DC locator pick a domain controller;
  the search base (`defaultNamingContext`) and domain DNS name are read from **RootDSE**.
- **Domain detection** — `NetGetJoinInformation` (Win32, `netapi32.dll`) distinguishes
  *not domain-joined* from *DC unreachable* before any LDAP call.
- **Finding a computer** — a subtree search from the naming context with the filter:

  ```
  (&(objectCategory=computer)(sAMAccountName=<escaped-host>$))
  ```

  `<escaped-host>` is RFC 4515-escaped user input. The search requests only the attributes it
  needs (never password-history attributes): `ms-Mcs-AdmPwd`,
  `ms-Mcs-AdmPwdExpirationTime`, `msLAPS-Password`, `msLAPS-EncryptedPassword`,
  `msLAPS-PasswordExpirationTime`, `distinguishedName`, `operatingSystem`,
  `operatingSystemVersion`, `lastLogonTimestamp`, and `userAccountControl`. The encrypted blob's
  bytes are not carried into Core; only its presence is recorded.

- **Suggesting on miss** — after `ComputerNotFound`, a best-effort prefix-only subtree search
  uses `(sAMAccountName=<escaped-prefix>*)`, requests only `sAMAccountName`, strips the trailing
  `$`, and is capped server-side/client-side at six names (five displayed plus one truncation
  marker). Inputs below three characters skip the query. A suggestion failure never masks the
  original error.

- **Rotating** — an LDAP modify-replace on the source's expiration attribute:
  Legacy → `ms-Mcs-AdmPwdExpirationTime = 0`; Windows LAPS → `msLAPS-PasswordExpirationTime`
  set to the current UTC FILETIME.

### Metadata tri-state and query-time snapshots

Directory expiration and last-logon values are Windows **FILETIME** integers (100-ns ticks since
1601-01-01 UTC). `FileTimeConverter` accepts only representable values; missing, malformed, or
out-of-range directory values become unknown rather than being guessed. An invalid
`ExpirationTimestamp` returned by the decryptor instead fails decryption (see §7).

| Metadata | Known value | Missing/invalid | Explicit sentinel |
|---|---|---|---|
| Password expiration | Local timestamp + relative phrase | **Unknown** | `long.MaxValue` → **Never**; `0` → **Expired** |
| Last AD logon | Approximate relative phrase | **Unknown** | `0` (1601 epoch) → **Never** |
| Computer account | UAC bit → **Disabled** or known active (row hidden) | **Unknown** row | none |

`IsExpirationKnown`, `IsLastLogonKnown`, and `IsAccountStateKnown` preserve that distinction.
Relative expiration/logon phrases are computed once when the query result is rendered and carry
`(at query)`; they do not tick while the window remains open. When both OS name and version are
missing, the row displays a dash. `lastLogonTimestamp` is replicated and can lag the true last
logon by about 14 days.

---

## 6. Source selection & LAPS attributes

When a computer has more than one kind of LAPS data (possible during a migration), the service
picks the source by this precedence (Windows LAPS wins over Legacy):

1. **Windows LAPS, encrypted** — `msLAPS-EncryptedPassword` present → decrypt (see §7).
2. **Windows LAPS, cleartext** — `msLAPS-Password` present → parse the JSON.
3. **Legacy LAPS, cleartext** — `ms-Mcs-AdmPwd` present → reject blank/whitespace-only values and
   lengths above 256 characters, then use it with account `Administrator`.
4. Otherwise → `LapsPasswordNotVisible` if either expiration attribute is present, else
   `NoLapsPassword`.

| LAPS type | Password attribute | Expiration attribute | Account |
|---|---|---|---|
| Legacy LAPS | `ms-Mcs-AdmPwd` (cleartext) | `ms-Mcs-AdmPwdExpirationTime` | always `Administrator` |
| Windows LAPS (cleartext) | `msLAPS-Password` (JSON) | `msLAPS-PasswordExpirationTime` | from the JSON |
| Windows LAPS (encrypted) | `msLAPS-EncryptedPassword` | `msLAPS-PasswordExpirationTime` | from the decryptor |

The confidential password attributes are omitted silently by AD when the operator lacks read
permission. A readable expiration attribute proves LAPS has managed the machine, allowing the
service to distinguish "managed but not readable" (`LapsPasswordNotVisible`) from "no LAPS data"
(`NoLapsPassword`). `ReadAccessDenied` remains for the rarer case where the computer object
itself is denied.

The `msLAPS-Password` JSON uses Microsoft's documented shape —
`{"n":"<account>","t":"<time>","p":"<password>"}`. The parser reads `n` and `p`, ignores `t`,
caps input at 64 KiB, and rejects malformed JSON, duplicate object members (including decoded
escape equivalents), nesting beyond 64 levels, and empty/non-string account or password values.
Diagnostics never echo the secret-bearing JSON. **Password-history attributes are never
requested or read. DSRM sources, including `EncryptedDSRMPassword`, are explicitly rejected and
out of scope.**

---

## 7. Decrypting encrypted Windows LAPS passwords

Encrypted Windows LAPS passwords are protected with **DPAPI-NG** and can only be decrypted by an
authorized principal. NewLAPS GUI does **not** implement cryptography itself — it delegates to
the **in-box official Windows LAPS tooling** ("Approach A").

The decryptor verifies absolute in-box paths for
`%SystemDirectory%\WindowsPowerShell\v1.0\powershell.exe` and the LAPS module, then runs a fixed
`-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command` script. A 32-bit process on 64-bit
Windows looks them up through `%windir%\Sysnative` (System32 is redirected to SysWOW64, which has
no LAPS module) and hands the 64-bit child the System32 module path. The **exact AD
distinguished name** and module path reach the child only through its environment block and are
read as `$env:` values by `Import-Module` and `Get-LapsADPassword -Identity <exactDn> -AsPlainText`.
Neither value is parsed as PowerShell code, and a short host name is never used as the decryption
identity.

The script is **Constrained Language compatible**, because WDAC/AppLocker script enforcement runs
`-Command` text in that mode: it uses only cmdlets, `$env:`, preference variables, core-type
casts/methods, and operators. Enums are projected with `[string]` casts and the expiration as UTC
ISO 8601 via `[datetime]`. Rather than setting `[Console]::OutputEncoding` (blocked there), it
escapes every non-ASCII character of the JSON as `\uXXXX`, so stdout is pure ASCII in any code page.
The runner decodes stdout as strict UTF-8 with BOM detection disabled; stderr, which is diagnostic
only and may be in the child's OEM code page, is decoded leniently.

The parser accepts one object or a one-element array and requires:

- a case-insensitive exact match between result `DistinguishedName` and the queried DN;
- `DecryptionStatus = Success` and `Source = EncryptedPassword` only;
- non-empty string account and password values;
- a valid optional `ExpirationTimestamp`: ISO 8601 text, or the Windows PowerShell 5.1
  `"\/Date(ms)\/"` form that JavaScriptSerializer returns as a UTC `DateTime`.

Windows PowerShell 5.1 can project the real enums as numbers, so the parser normalizes
`Success=1`, `Unauthorized=2`, and `EncryptedPassword=3` as well as their string forms; other
status/source values fail closed. Duplicate JSON members and nesting beyond 64 levels are rejected
before deserialization. The decrypted password exists only on the in-memory stdout pipe and is
never written to disk, a log, or a diagnostic string.

### Child-process boundary

The native runner creates PowerShell suspended with `CREATE_SUSPENDED |
EXTENDED_STARTUPINFO_PRESENT`, assigns it to a kill-on-close **Job Object**, and only then resumes
it. `STARTUPINFOEX` uses `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` to allow inheritance of exactly three
handles — NUL stdin, stdout pipe, and stderr pipe — rather than every inheritable handle in the
parent; `STARTUPINFOEX.cb` covers the extended structure and `STARTF_USESTDHANDLES` wires them.
Descendants inherit the job and are terminated when its last handle closes.

Execution is limited to 30 seconds, including suspended startup. Startup runs on an observed
worker under the combined deadline/cancellation token; `CreateProcess` checks cancellation after
returning, and a process/result that arrives after the deadline is terminated with all retained
handles closed. The child receives an explicit Unicode environment block built from
`ProcessStartInfo.EnvironmentVariables`. Stdout/stderr are drained concurrently (stdout strict
UTF-8, stderr lenient) and capped at 64 KiB characters each; truncation fails decryption. Cancellation or timeout terminates the
process tree, and late task/process faults are observed so they cannot become unobserved exceptions.

---

## 8. Error model

Modules communicate only through `Core` types and never throw across boundaries for *expected*
problems. Operations return a `Result` / `Result<T>` carrying:

- `IsSuccess`, an optional `Value`,
- a `LapsErrorCode` (`None = 0` on success), and
- a developer-facing `Diagnostic` (never shown raw to users, and never containing a secret).

`LapsErrorCode` contains:

`None`, `NotDomainJoined`, `DomainControllerUnreachable`, `ComputerNotFound`, `NoLapsPassword`,
`LapsPasswordNotVisible`, `ReadAccessDenied`, `NotAuthorizedDecryptor`, `DecryptionFailed`,
`RotateAccessDenied`, `RotationOutcomeUnknown`, `LapsToolingUnavailable`, `RdpClientUnavailable`,
`RdpTargetInvalid`, `RdpUsernameHintFailed`, `RdpHostUnreachable`, `Unknown`.

`RotationOutcomeUnknown` means a modify was sent but its outcome could not be confirmed; the old
credential is invalidated conservatively. `RdpTargetInvalid` means the host or local account name
was unsafe, not that mstsc was unavailable. `RdpUsernameHintFailed` means the Remote Desktop
username hint/session record could not be prepared or tracked; no password is implicated.
`RdpHostUnreachable` means the side-effect-free 3389 preflight failed, so no clipboard write or
launch occurred. The App maps each code to an
English status string (`StatusMessages`); Core and Infrastructure never build user-facing text.
LDAP and PowerShell failures are translated by small, pure, unit-tested mappers
(`LdapErrorMapper`, `LapsDecryptorErrorMapper`). Unexpected command faults become `Unknown`
without exposing exception details.

---

## 9. Security & privacy

These are enforced by design:

- **Integrated authentication and least privilege.** Every AD read, decryption, and rotation
  runs as the current Windows user. The tool grants no access of its own and offers no "run as
  another user".
- **No persistence of secrets by the tool.** Passwords live in memory while displayed or on the
  clipboard until ownership-checked clearing. Nothing is written to a file; there is no logging,
  caching, or query history. Starting a query or successfully rotating masks/clears the old
  credential. The user is told not to select **Remember me** in the RDP prompt.
- **LDAP injection prevention and transport protection.** User-supplied filter values are RFC
  4515-escaped, and LDAPv3 signing/SASL sealing are mandatory before bind.
- **Decryption injection safety and isolation.** Exact DN/module values reach a fixed,
  Constrained-Language-compatible script only as environment values; only absolute in-box paths run; a suspended child enters a kill-on-close Job
  Object before execution and inherits only NUL/stdout/stderr through `STARTUPINFOEX`.
- **Clipboard content minimization.** A copy publishes the secret only in `CF_UNICODETEXT`, with
  `CF_TEXT` and `CF_OEMTEXT` as empty placeholders and an explicit locale. Before exposing text,
  the same `OpenClipboard` transaction installs `ExcludeClipboardContentFromMonitorProcessing`,
  `CanIncludeInClipboardHistory`, and `CanUploadToCloudClipboard` with exclusion values. Failure
  to register/install a required privacy format fails the copy and rolls back uncertain content.
- **Clipboard ownership lifecycle.** The Unicode allocation contains the UTF-16 secret and a
  random allocation identity after its NUL terminator. A private format carries a random token;
  the clipboard sequence number is captured after commit. Clearing validates token + sequence +
  exact allocation identity and empties the clipboard under one `OpenClipboard` critical section,
  so a later copy — even identical text — is preserved. Failed/canceled transitions roll back or
  clean a late publication only when that full identity still matches.
- **Clipboard timing and limits.** Copy uses short-lived STA threads with bounded native attempts.
  Only transient `ExternalException` failures are retried. A timed-out native attempt is canceled,
  tracked through late commit/rollback/cleanup, and quiesced during shutdown — never blindly
  retried. Late cleanup failure is retained as a terminal `ClipboardCleanupException` for shutdown.
  The initial clear is scheduled after 30 seconds, with 1/2/4-second bounded retries and a warning
  if clearing still fails. If scheduling fails but immediate cleanup succeeds, the status reports
  verified immediate cleanup. Third-party clipboard managers that ignore/bypass Windows formats,
  and crashes or forced termination that cannot run managed shutdown, are outside the guarantee.
- **Username-only RDP staging.** The connector receives no password and writes no Credential
  Manager entry. Transactional registry records preserve/restore the prior username hint,
  support overlapping sessions, and reconcile stale records without overwriting unrelated
  external changes. The TCP 3389 probe is availability-only, not DNS identity pinning.
- **Rotation is non-destructive and confirmed.** It only marks the password expired in AD, never
  contacts the target machine, and requires confirmation before changing directory state.
- **No password history; current domain only.** No cross-domain/forest queries and no DSRM path.

---

## 10. Threading, cancellation & shutdown

`IDirectoryService`, `ILapsDecryptor`, and `ILapsService` asynchronous I/O runs off the UI thread.
The ViewModel serializes Query, Copy, Rotate, and Connect through one `SemaphoreSlim` operation
gate, including confirmation and clipboard awaits; `AsyncRelayCommand` running counts stay correct
even for overlapping direct `ExecuteAsync` calls. Domain detection starts after the window is shown.

The ViewModel captures `SynchronizationContext.Current`. Status properties and `StatusChanged`
(WPF UI Automation) are applied directly only on that context; otherwise they are posted back to
it. Service/clipboard awaits use `ConfigureAwait(false)` where continuation affinity is unwanted,
so clipboard publishing and cleanup do not depend on a dispatcher that `OnExit` may be blocking.

Cancellation flows from an app-lifetime `CancellationTokenSource`. Normal shutdown first marks
the ViewModel as shutting down (blocking new operations/writes), invalidates timer generations,
then cancels queued/in-flight service operations. Native boundaries are independently bounded:
30-second LDAP and LAPS child-process deadlines, a 2-second overall RDP probe, and 1-second native
clipboard attempts. Only transient `ExternalException` clipboard failures retry (up to three,
300 ms apart); timed-out attempts are tracked and quiesced, not retried. A native LDAP modify
already sent when canceled, timed out, or disconnected returns `RotationOutcomeUnknown` and is
never reported as success.

The 30-second clipboard timer is a one-shot `DispatcherTimer`. `ClipboardService` serializes its
public native operations and uses short-lived STA threads. Timed-out attempts remain in a tracked
set until their late result and ownership-checked cleanup reach a terminal state; `QuiesceAsync`
waits within a caller-supplied bound and retains/surfaces late cleanup failure. Delayed status
updates use `SetStatusIfCurrent` to revalidate operation/status versions on the captured UI context
immediately before applying. Failed scheduled clears retry at 1/2/4 seconds. RDP launch/cleanup
uses `Task.Run` plus GUID-keyed `Process.Exited` events, not a blocking wait thread or parent
`ProcessExit` handler.

`App.OnExit` synchronously bounds `ClearClipboardForShutdownAsync` to five seconds. That method
blocks new clipboard writes, cancels service operations/timers, waits for pending writes, awaits
bounded clipboard quiescence (including late commit/rollback/cleanup), and then clears only the
exact owned token. Quiescence timeout does not forget native work. Crashes and forced termination
cannot run this managed path; stale non-secret RDP hint records are reconciled on later use.

---

## 11. Build, test & packaging

`global.json` selects SDK 10.0.404 (`latestPatch`), `NuGet.Config` clears other package sources,
and `RestorePackagesWithLockFile` commits a `packages.lock.json` beside every project. Nullable
analysis and compiler warnings are errors; builds are deterministic.

```bash
# Locked restore
dotnet restore NewLapsGui.sln --locked-mode

# Release build — warnings as errors, no debug symbols
dotnet build NewLapsGui.sln -c Release --no-restore -p:DebugType=None -p:DebugSymbols=false -warnaserror

# Unit gate (integration tests are tagged [Category=Integration] and excluded)
dotnet test NewLapsGui.sln -c Release --no-build --no-restore --filter Category!=Integration

# Verified no-install release (framework-dependent; exe + config + 2 DLLs)
build-release.cmd
```

`build-release.cmd` invokes `package-release.ps1 -RunPipeline`. One repository mutex is acquired
before locked restore and held across the warning-as-error Release build, exact-build unit gate,
no-rebuild publish, verification, and packaging. `package-release.ps1` then:

- verifies the exact four-file payload against both App and testhost `bin\Release\net48` output
  copies, versions (rejecting nonzero four-part revisions), AnyCPU/MSIL metadata, and .NET 4.8 config;
- optionally signs the exe and both DLLs, verifies signatures, and normalizes payload timestamps;
- creates a ZIP with fixed entry order, external attributes, and 1980-01-01 timestamps, verifies
  every entry hash/order/attribute, and writes a `.zip.sha256` sidecar;
- stages same-version folder/ZIP/sidecar replacement and restores the previous artifacts on failure.

Signing is controlled by `NEWLAPS_SIGN_CERTIFICATE` (PFX path, thumbprint, or subject) and
`NEWLAPS_SIGN_PASSWORD` (for a protected PFX). `NEWLAPS_REQUIRE_SIGNATURE=1` makes missing/invalid
signatures fatal. The repository supplies no certificate or private key, so current artifacts are
unsigned unless a trusted certificate is supplied at package time. Authenticode signature bytes
depend on the certificate, key, and signing environment; the deterministic-ZIP guarantee applies
to a given finalized payload, not to identical signatures across different signing setups.

The unit suite covers orchestration, strict JSON/DN/enum/UTF-8 parsing, error mappers, bounded LDAP
and process behavior, the `STARTUPINFOEX` handle allow-list/Job Object, native clipboard ownership
and privacy formats, RDP preflight/transaction/stale reconciliation, metadata tri-state, rotation
masking, cancellation, and ViewModel status/lifecycle behavior. Tagged Windows integration tests
exercise real clipboard locking/ownership and process-tree timeout/cancellation; live AD/LAPS tests
remain optional and require a domain-joined authorized host. The shield-and-key icon is embedded
in the exe for Explorer and window/taskbar use.

---

## 12. Prerequisites

- **Operating system:** Windows 10 version 1903+ or Windows 11, joined to the domain that holds
  the target computers.
- **Runtime:** .NET Framework 4.8 — included with Windows 11 and current Windows 10 installations;
  install 4.8 on older supported Windows if absent. The release is framework-dependent, not
  self-contained.
- **For encrypted Windows LAPS only:** the in-box Windows LAPS PowerShell tooling
  (`Get-LapsADPassword`), present on Windows 11 22H2+ and Windows 10 with the April 2023
  cumulative update or later.
- **AD permissions** (delegated to the operator's account, independently):
  - read a cleartext password → read access to the LAPS password attribute;
  - decrypt an encrypted password → membership of the authorized-decryptors group;
  - force rotation → write access to the expiration attribute.
- **Out of scope:** DSRM credentials, cross-domain/forest search, bulk operations, file export,
  immediate remote rotation, and password-history access.
