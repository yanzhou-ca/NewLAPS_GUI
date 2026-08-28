# NewLAPS GUI — Technical Overview

This document explains how NewLAPS GUI is built: the technology stack, how it talks to Active
Directory, how it decrypts passwords, its internal architecture, the error model, and the
security/privacy guarantees. It reflects the **as-built** application.

---

## 1. What it is

A single-window Windows desktop tool that retrieves and force-rotates the **local
administrator password** of a domain-joined Windows computer from **on-premises Active
Directory**, and can launch a **Remote Desktop session signed in with the retrieved
credential**. It supports both **Legacy LAPS** (`ms-Mcs-AdmPwd`) and **Windows LAPS**
(`msLAPS-*`), in **cleartext** and **encrypted** form, and acts entirely as the **current
logged-on Windows user** — it never prompts for or stores credentials of its own.

---

## 2. Technology stack

| Concern | Choice |
|---|---|
| Language | C# (nullable reference types on; warnings-as-errors) |
| Runtime | **.NET Framework 4.8** — *in-box* on Windows 10/11, so nothing is bundled |
| UI framework | **WPF** with a hand-styled Fluent 2 theme (no UI/control library) |
| MVVM | A tiny hand-rolled `ObservableObject` + `RelayCommand`/`AsyncRelayCommand` (no MVVM library) |
| Directory access | LDAP via **`System.DirectoryServices.Protocols`** (in-box) |
| Encrypted decryption | In-box **Windows LAPS** PowerShell module, invoked through `powershell.exe` (in-box) |
| Remote Desktop connect | In-box **Credential Manager API** (`advapi32` P/Invoke) + in-box **`mstsc.exe`** |
| JSON | In-box `System.Web.Script.Serialization.JavaScriptSerializer` (no third-party JSON) |
| Tests | xUnit + NSubstitute; coverage via coverlet.msbuild |
| Distribution | No-install, framework-dependent — the published folder is just the exe + 2 DLLs (~105 KB) |

**Why .NET Framework 4.8 / WPF?** The runtime is part of Windows, so the deliverable is tiny
(~105 KB) and needs no installer — the same deployment model as the legacy LAPS UI. Every
dependency is an in-box framework assembly; nothing third-party ships with the app.

---

## 3. Solution architecture

Four projects with a strictly **one-directional** dependency graph:

```
NewLapsGui.Core            (contracts + orchestration logic; no platform I/O)
        ▲          ▲
        │          │
NewLapsGui.Infrastructure  (LDAP + PowerShell implementations of Core interfaces)
        ▲
        │
NewLapsGui.App             (WPF: View, ViewModel, UI services, composition root)

NewLapsGui.Tests           (xUnit unit tests; references Core, Infrastructure, App)
```

- **`NewLapsGui.Core`** — all contracts (DTOs, enums, `Result`/`Result<T>`, the five
  interfaces), the orchestrating **`LapsService`**, the **`WindowsLapsJsonParser`**, and pure
  helpers (`LdapFilterEscaper`, `FileTimeConverter`). No LDAP, PowerShell, or UI references.
  This is where the testable logic lives.
- **`NewLapsGui.Infrastructure`** — the I/O implementations: `LdapDirectoryService`
  (`System.DirectoryServices.Protocols`), `WindowsLapsPowerShellDecryptor` (child-process
  `powershell.exe`), and `WindowsRdpConnector` (Credential Manager API + child-process
  `mstsc.exe`). Each implements a `Core` interface.
- **`NewLapsGui.App`** — the WPF app: `MainWindow` (View, binding only), `MainViewModel` (all
  UI behaviour), WPF UI services (`ClipboardService`, `DialogService`, `DelayScheduler`),
  `StatusMessages` (error-code → English text), the Fluent theme, and the **composition root**.
- **`NewLapsGui.Tests`** — unit tests for the logic surfaces.

### Dependency inversion

Modules depend only on interfaces declared in `Core`, never on each other's concrete classes.
The five contracts are:

| Interface | Responsibility | Concrete implementation |
|---|---|---|
| `IDirectoryService` | Detect domain, find a computer, write the expiration attribute | `LdapDirectoryService` (Infrastructure) |
| `ILapsDecryptor` | Retrieve + decrypt an encrypted Windows LAPS password | `WindowsLapsPowerShellDecryptor` (Infrastructure) |
| `IWindowsLapsJsonParser` | Parse the `msLAPS-Password` cleartext JSON | `WindowsLapsJsonParser` (Core) |
| `ILapsService` | Orchestrate the above into a result | `LapsService` (Core) |
| `IRdpConnectService` | Stage the credential, launch `mstsc.exe`, clean up afterwards | `WindowsRdpConnector` (Infrastructure) |

The concrete types are wired to the interfaces once, in `App.OnStartup` (the composition
root). This keeps the orchestration logic and the ViewModel fully unit-testable with mocks.

---

## 4. Request & data flow

### Query (retrieve a password)

```
MainWindow → MainViewModel.QueryCommand
  → ILapsService.GetPasswordAsync(host)
      → IDirectoryService.FindComputerAsync(host)          [LDAP, current user]
          reads the LAPS attributes + DN
      → choose source by precedence (see §6)
      → resolve the credential:
          • encrypted  → ILapsDecryptor.GetDecryptedPasswordAsync(host)   [in-box LAPS tooling]
          • cleartext  → IWindowsLapsJsonParser.Parse(json)
          • legacy     → account "Administrator" + the raw attribute value
      → resolve expiration (FileTimeConverter)
  ← Result<LapsPasswordInfo>
MainViewModel updates bound state → the View shows the password + metadata (or a status error).
```

### Rotate (force a password change)

```
MainViewModel.RotateCommand → IDialogService.ConfirmAsync (must be confirmed)
  → ILapsService.RotatePasswordAsync(currentInfo)
      → IDirectoryService.MarkPasswordExpiredAsync(dn, source)   [LDAP modify]
  ← Result
Status: "Password expired. The computer will set a new one on its next Group Policy refresh —
typically within about two hours. Query again to check for the new password; running gpupdate on
the client forces an earlier rotation."
```

Rotation **only marks the password expired in AD** — the client changes it on its next LAPS /
Group Policy refresh. The tool never contacts the target computer. On success the card's
expiration display is immediately updated to **Expired** locally (instead of the stale future
time); re-running the query for the same computer shows the new password with a future
expiration once the client has rotated. The expiration attribute is the
rotation signal — no password history is read or stored.

### RDP connect (sign in with the retrieved credential)

```
MainWindow → MainViewModel.ConnectCommand
  → IRdpConnectService.ConnectAsync(computer, account, password)
      → capture the user's existing TERMSRV/<computer> credential + UsernameHint, if any
      → CredWrite TERMSRV/<computer>  (Domain Password type, "<computer>\<account>", blob)  [advapi32]
      → write HKCU\...\Terminal Server Client\Servers\<computer>\UsernameHint
      → launch mstsc.exe /v:<computer>                                              [in-box]
      → track the session; when the launched mstsc process exits:
          restore the displaced state, or delete the staged credential + UsernameHint
  ← Result (as soon as the client has launched, not when the session closes)
```

The RDP client signs in silently only when **both** halves of the state its own "Remember
me" writes are present: the `TERMSRV/<computer>` credential (consulted by mstsc / CredSSP /
NLA) **and** the per-server `UsernameHint` registry value. Staging the credential alone makes
the client fall back to an interactive prompt ("the logon attempt failed" + a "Remember me"
checkbox), so the connector stages both — and removes both again as soon as the session
process ends. Nothing is ever remembered, which matters because LAPS passwords rotate and a
persisted credential would go stale (and fail the next connect). The credential is written
through the Credential Manager **API** with the same Enterprise persistence `cmdkey` uses —
the password travels as an in-memory blob and never appears on a command line, which also
keeps passwords containing quotes or backslashes safe. The account is always staged in
local-account form (`<computer>\<account>` — the only down-level form the Credential Manager
accepts for Domain Password entries), because LAPS accounts live in the target's SAM, not in
the domain. If the tool exits before the session does, a process-exit hook removes anything
still staged (best effort).

**Credential Guard degradation.** On client machines running Windows Defender Credential
Guard, the OS refuses to delegate *saved* credentials to Remote Desktop by design — the
client shows "Windows Defender Credential Guard does not allow using saved credentials" and
falls back to an interactive prompt regardless of any staged state. A stored TERMSRV
credential would also make that prompt default its "Remember me" checkbox to checked, while
the per-server `UsernameHint` alone only pre-fills the user name (without any hint the
prompt defaults it to the host's current account). Since a rotated LAPS password must never
be remembered, the connector detects Credential Guard (`CredentialGuardState`: the VBS
scenario / `LsaCfgFlags` registry values) via
`IRdpConnectService.CanUseSavedCredentials()` and, when blocked, stages **only the
UsernameHint — no credential**: the prompt shows the LAPS account pre-filled with the
checkbox unchecked. The ViewModel additionally copies the password to the clipboard with the
same 30-second compare-before-clear hygiene as Copy, so the sign-in is one Ctrl+V away. A
silent sign-in on such machines is impossible at the OS layer. On both paths the session-end
cleanup removes any `TERMSRV/<host>` credential / `UsernameHint` that appeared during the
session — including anything a manually checked "Remember me" wrote.

---

## 5. Communicating with Active Directory (LDAP)

All directory access uses `System.DirectoryServices.Protocols.LdapConnection`.

- **Authentication** — `AuthType.Negotiate` (Kerberos/NTLM) with **no credentials passed**, so
  the connection runs as the current Windows logon identity. Nothing is prompted for or stored.
- **Connecting** — a *serverless* bind lets the Windows DC locator pick a domain controller;
  the search base (`defaultNamingContext`) and domain DNS name are read from **RootDSE**.
- **Domain detection** — `NetGetJoinInformation` (Win32, `netapi32.dll`) distinguishes
  *not domain-joined* from *DC unreachable* before any LDAP call.
- **Finding a computer** — a subtree search from the naming context with the filter:

  ```
  (&(objectCategory=computer)(sAMAccountName=<escaped-host>$))
  ```

  `<escaped-host>` is the user's input passed through `LdapFilterEscaper` (RFC 4515). The search
  requests **only** the attributes it needs (never the history attributes):

  `ms-Mcs-AdmPwd`, `ms-Mcs-AdmPwdExpirationTime`, `msLAPS-Password`,
  `msLAPS-EncryptedPassword`, `msLAPS-PasswordExpirationTime`, `distinguishedName`.

- **Suggesting on miss** — when the exact lookup above returns no entry (`ComputerNotFound`),
  the service makes a best-effort second query for "did you mean" suggestions:

  ```
  (&(objectCategory=computer)(sAMAccountName=<escaped-prefix>*))
  ```

  Prefix-only (no `*x*` substring): `sAMAccountName` is indexed, so a leading-substring match
  is fast even on large domains, whereas a substring would be an unindexed full scan and would
  turn this into a directory browser. The user's input is RFC 4515-escaped, so a typed `*` or
  `(` cannot alter the filter — the `*` wildcard is added by the code. The query requests only
  `sAMAccountName`, is capped server-side (`SizeLimit` = one more than the display cap, so
  truncation is detectable), strips the trailing `$` to return the short name the user types,
  and short-circuits for inputs below three characters (noise). A suggestion failure never
  masks the original `ComputerNotFound` error; the UI falls back to the plain message.

- **Rotating** — an LDAP modify-replace on the expiration attribute chosen by source:
  Legacy → `ms-Mcs-AdmPwdExpirationTime = 0`; Windows LAPS → `msLAPS-PasswordExpirationTime`
  set to "now" (a current Windows FILETIME).

Expiration values are Windows **FILETIME** integers (100-ns ticks since 1601-01-01 UTC);
`FileTimeConverter` centralizes the conversion and the sentinels — `0` is the LAPS "expired"
value (it converts to a past instant and renders "Expired"), while `long.MaxValue` means
"never expires" — and the UI shows the result in **local time** ("Expired" when in the past,
"Never" when absent / never).

---

## 6. Source selection & LAPS attributes

When a computer has more than one kind of LAPS data (possible during a migration), the service
picks the source by this precedence (Windows LAPS wins over Legacy):

1. **Windows LAPS, encrypted** — `msLAPS-EncryptedPassword` present → decrypt (see §7).
2. **Windows LAPS, cleartext** — `msLAPS-Password` present → parse the JSON.
3. **Legacy LAPS, cleartext** — `ms-Mcs-AdmPwd` present → use it with account `Administrator`.
4. Otherwise → `NoLapsPassword`.

| LAPS type | Password attribute | Expiration attribute | Account |
|---|---|---|---|
| Legacy LAPS | `ms-Mcs-AdmPwd` (cleartext) | `ms-Mcs-AdmPwdExpirationTime` | always `Administrator` |
| Windows LAPS (cleartext) | `msLAPS-Password` (JSON) | `msLAPS-PasswordExpirationTime` | from the JSON |
| Windows LAPS (encrypted) | `msLAPS-EncryptedPassword` | `msLAPS-PasswordExpirationTime` | from the decryptor |

The `msLAPS-Password` JSON uses Microsoft's documented shape — `{"n":"<account>","t":"<time>","p":"<password>"}` — and the parser reads `n` (account) and `p` (password); the field names are isolated in one place. **Password history attributes are never requested or read.**

---

## 7. Decrypting encrypted Windows LAPS passwords

Encrypted Windows LAPS passwords are protected with **DPAPI-NG** and can only be decrypted by an
authorized principal. NewLAPS GUI does **not** implement any cryptography itself — it delegates
to the **in-box official Windows LAPS tooling** ("Approach A").

The decryptor launches the in-box **`powershell.exe`** as a child process and runs:

```
Get-LapsADPassword -Identity $env:NEWLAPS_DECRYPT_TARGET -AsPlainText -ErrorAction Stop | ConvertTo-Json -Compress
```

- The cmdlet performs retrieval **and** decryption using the operator's own AD identity and
  returns the account + password, which the tool reads from the JSON on the child's standard
  output.
- The **host name is passed via an environment variable** and referenced as `$env:…` inside the
  script, so it is never parsed as PowerShell code (injection-safe).
- The decrypted password exists only on the in-memory stdout pipe; it is never written to disk,
  a log, or any diagnostic string.

Using the child-process form (rather than hosting the PowerShell engine in-process) keeps the
in-box LAPS engine out of the deliverable, which is why the app stays tiny.

---

## 8. Error model

Modules communicate only through `Core` types and never throw across boundaries for *expected*
problems. Operations return a `Result` / `Result<T>` carrying:

- `IsSuccess`, an optional `Value`,
- a `LapsErrorCode`, and
- a developer-facing `Diagnostic` (never shown raw to users, and never containing a secret).

`LapsErrorCode` enumerates every expected failure:

`NotDomainJoined`, `DomainControllerUnreachable`, `ComputerNotFound`, `NoLapsPassword`,
`LapsPasswordNotVisible`, `ReadAccessDenied`, `NotAuthorizedDecryptor`, `DecryptionFailed`,
`RotateAccessDenied`, `LapsToolingUnavailable`, `RdpClientUnavailable`,
`RdpCredentialStoreFailed`, `Unknown`.

`NoLapsPassword` and `LapsPasswordNotVisible` both mean "no password to show", but the latter
is chosen when a LAPS expiration attribute is present — proof that LAPS has managed the
machine — while the confidential password attribute itself was omitted (insufficient read
permission) or removed. The LAPS password attributes are confidential, so without read
permission AD omits them silently rather than erroring; the non-confidential expiration
attributes are the evidence that lets the service tell "never enrolled" from "managed but not
readable to you". (`ReadAccessDenied` remains for the rarer case where the computer object
itself is denied.)

The App layer maps each code to an English status string (`StatusMessages`); Core and
Infrastructure never build user-facing text. LDAP and PowerShell failures are translated to
these codes by small, pure, unit-tested mappers (`LdapErrorMapper`, `LapsDecryptorErrorMapper`).

---

## 9. Security & privacy

These are enforced by design:

- **Integrated authentication for all AD operations.** Every read, decryption, and rotation
  runs as the current Windows user (Kerberos/NTLM). The tool never prompts for or stores
  credentials of its own, and offers no "run as another user". The single deliberate
  exception is the **RDP connect**, which hands the *queried LAPS* credential to the in-box
  RDP client (see the staging bullet below) — no other credential is ever touched.
- **Least privilege.** The tool grants no access of its own — an operation succeeds only if the
  operator's AD account is already authorized (read the confidential password attribute, be an
  authorized decryptor, or have write access to the expiration attribute).
- **No persistence of secrets.** The password lives only in memory while displayed. It is
  cleared (masked) at the start of every new query. Nothing is written to a file; there is
  **no logging**, no caching, and no query history. The RDP credential exists only in the
  Credential Manager while its session runs (see below).
- **RDP credential staging is bounded.** The credential and the per-server `UsernameHint` are
  written via in-box APIs (the password as an in-memory blob — never a command line), removed
  as soon as the session process ends, and any displaced pre-existing state is captured first
  and restored. Nothing is ever left remembered — a rotated LAPS password must never sit in
  the credential store. A process-exit hook removes anything still staged. The staged entry
  is the same `TERMSRV/<computer>` kind the RDP client itself manages.
- **No password history.** The LAPS `*History` attributes are never requested or shown.
- **LDAP injection prevention.** Every user-supplied value placed in an LDAP filter is escaped
  per **RFC 4515** (`LdapFilterEscaper`).
- **Decryption injection safety.** The host name reaches `powershell.exe` as an environment
  variable, never as part of the command string.
- **Rotation is non-destructive and confirmed.** It only marks the password expired in AD and
  always shows a confirmation dialog first; it never contacts the target machine.
- **Clipboard hygiene.** A copied password is automatically cleared after **30 seconds**, using
  a *compare-before-clear* (it only wipes the clipboard if it still holds the copied password,
  so it won't erase something the user copied afterwards).
- **Current domain only.** No cross-domain or cross-forest queries.

---

## 10. Threading

`IDirectoryService`, `ILapsDecryptor`, and `ILapsService` methods are asynchronous and run off
the UI thread (directory and PowerShell work is dispatched to a background thread). The ViewModel
awaits them; the WPF UI services (`ClipboardService`, `DelayScheduler`) marshal their callbacks
back to the UI thread via the `Dispatcher`. The 30-second clipboard timer is a one-shot
`DispatcherTimer`. The RDP connect launches `mstsc.exe` and waits for it on a background thread
solely to trigger the credential cleanup when the session ends.

---

## 11. Build, test & packaging

```bash
# Build — warnings are treated as errors (nullable reference types on)
dotnet build NewLapsGui.sln -warnaserror

# Unit tests (integration tests are tagged [Category=Integration] and excluded)
dotnet test NewLapsGui.sln --filter Category!=Integration

# Coverage on the logic modules (coverlet.msbuild; target ≥ 80% line + branch)
dotnet test src/NewLapsGui.Tests/NewLapsGui.Tests.csproj --filter Category!=Integration ^
  -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura

# No-install release (framework-dependent; ~105 KB: exe + 2 DLLs + .config)
dotnet publish src/NewLapsGui.App -c Release -p:DebugType=none
```

- **Quality gate:** zero-warning build, all unit tests green, and ≥ 80 % line + branch coverage
  on the logic types (`LdapFilterEscaper`, `FileTimeConverter`, `WindowsLapsJsonParser`,
  `LapsService`, `MainViewModel`).
- **Unit tests** cover the orchestration (source precedence, error propagation, rotation),
  the parser and helpers, the error mappers, and the full `MainViewModel` behaviour (with mocked
  services and a fake scheduler). The two I/O classes (`LdapDirectoryService`,
  `WindowsLapsPowerShellDecryptor`) are validated by **optional integration tests** that require
  a live domain / LAPS host and are skipped by the gate.
- **Icon:** a deep-blue shield enclosing a gold key, embedded in the exe (Explorer + window).

---

## 12. Prerequisites

- **Operating system:** Windows 10 (1809+) or Windows 11, **joined to the domain** that holds
  the target computers.
- **Runtime:** .NET Framework 4.8 — in-box on those Windows versions (nothing to install).
- **For encrypted Windows LAPS only:** the in-box Windows LAPS PowerShell tooling
  (`Get-LapsADPassword`), present on Windows 11 22H2+ and Windows 10 with the April 2023
  cumulative update or later.
- **AD permissions** (delegated to the operator's account, independently):
  - read a cleartext password → read access to the LAPS password attribute;
  - decrypt an encrypted password → membership of the authorized-decryptors group;
  - force rotation → write access to the expiration attribute.
