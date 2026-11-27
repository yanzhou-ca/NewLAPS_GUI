# NewLAPS GUI

A tiny, no-install Windows desktop tool for retrieving and force-rotating the **local
administrator password** of a domain-joined Windows computer from on-premises **Active
Directory** — for both **Legacy LAPS** and **Windows LAPS**, in cleartext or encrypted form.

It authenticates as the **currently logged-on Windows user** (no credentials are ever entered
or stored). The framework-dependent payload is four files (~215 KiB unpacked: the exe, config,
and two DLLs), not self-contained; copy the folder and run, no installer.

---

## Features

**Password retrieval**
- 🔎 Look up a computer by **short host name** (e.g. `PC001`); `Enter` or the **Query** button runs the lookup.
- 🌐 **Auto-detects the current domain** — you never type a domain name. If the machine isn't domain-joined, the query controls are disabled with a clear notice.
- 🧭 Supports **Legacy LAPS** (`ms-Mcs-AdmPwd`) and **Windows LAPS** (`msLAPS-*`), in both **cleartext** and **encrypted** form, and automatically picks the right source (Windows LAPS takes precedence over Legacy).
- 🔓 **Decrypts encrypted Windows LAPS** passwords using the in-box official Windows LAPS tooling and your own AD identity — no custom cryptography. Decryption is bound to the exact distinguished name returned by the query.
- 💡 When no exact match is found, suggests **similar computer names** (prefix match, up to five) so a typo is easy to spot.

**Result display**
- Shows the **password** plus useful metadata: **Account**, **Expires** (local time plus a relative phrase), **Source** (e.g. *Windows LAPS (encrypted)*), the located computer's **distinguished name**, **Operating system**, **Last AD logon** (approximate — the replicated attribute can lag ~14 days), and — only for a problem or unknown state — a red **Computer account** row.
- Expiration and last-logon relative phrases are **query-time snapshots**, marked `(at query)`, not live countdowns. Missing or invalid expiration/logon metadata is **Unknown**; only an explicit never/never-logged-on sentinel is **Never**. The Legacy expiration value `0` is **Expired**, not Never.
- 🔡 The password is rendered in a **large, disambiguating monospace font** (with a slashed zero) so look-alike characters — `I`/`l`/`1`, `O`/`0`/`o` — are easy to read.

**Password handling**
- 👁 **Show / Hide** toggle (the password is shown in cleartext immediately after a successful query).
- 📋 **Copy** to clipboard, with an initial automatic clear after **30 seconds** and bounded retries if Windows keeps the clipboard locked. Ownership is checked before every clear so a later copy is not wiped.
- 🙈 **Masks and clears the previous credential** when a new query starts. A successful **Expire password now** also masks/clears it and hides the old result; query again after the client rotates to retrieve the new password.

**Remote Desktop**
- 🖥 **Remote Desktop** preflights the target **before copying**: it validates the names, probes TCP 3389, and verifies the absolute in-box `mstsc.exe` path without registry or clipboard side effects. The 3389 probe is availability-only, not DNS identity pinning; `mstsc` resolves the host independently.
  - After successful preflight, the queried password is copied and the client launches as `<system>\mstsc.exe /v:<computer> /prompt`. Paste with **Ctrl+V** into the Windows Security prompt; do not select **Remember me**. IPv6 targets are shown as `[address]\account`.
  - Only the username (`<computer>\<account>`, with IPv6 bracketed) is staged, in a transactional per-server `UsernameHint` registry session with rollback and stale-session reconciliation. Unsafe host/account names produce a target-validation error, not an mstsc-availability error. The connector never receives the password and writes no Credential Manager entry.
  - Any launch failure, cancellation, or exception clears the app-owned clipboard copy immediately, with bounded cleanup retries. A failed preflight or busy clipboard does not launch the client, and the displayed password remains available for a manual connection.
  - Non-standard RDP ports or gateway-only reachability can fail the 3389 preflight; use the manual copy fallback in those cases. The target computer must have Remote Desktop enabled.

**Rotation**
- 🔁 **Expire password now** marks the password expired in AD (Legacy or Windows LAPS). The client changes its password on its next policy refresh — the tool never contacts the target machine.
- 🔃 After expiring, the old credential is gone from the UI. Run the query again after the client has rotated to see the new password and its future expiration; the expiration attribute is the rotation signal, and no password history is read. If the connection ends after the modify is sent, the outcome is uncertain: the app conservatively masks/clears the old credential and asks you to query again.
- ✅ Always asks for **confirmation** first.

**Design & distribution**
- 🎨 Clean **Fluent**-styled single window with a status line for progress and clear, plain-English error messages.
- 🌗 **Follows the Windows app theme at startup** — no setting to choose and nothing persisted. Restart the app after an OS theme change.
- 🪟 **Native window feel on Windows 11**: the title bar follows the app theme and the window uses the Mica backdrop material; on Windows 10 it degrades to the solid Fluent surface.
- The detected domain appears in the **client-area header**, not the title bar.
- 📦 **No install**: a framework-dependent folder containing `NewLapsGui.App.exe`, `NewLapsGui.App.exe.config`, `NewLapsGui.Core.dll`, and `NewLapsGui.Infrastructure.dll` (~215 KiB unpacked), requiring .NET Framework 4.8.

---

## Requirements

- **Windows 10 version 1903+ or Windows 11**, **joined to the domain** that contains the target computers.
- **.NET Framework 4.8** — included with Windows 11 and current Windows 10 installations; install 4.8 on older supported Windows if it is absent.
- **For encrypted Windows LAPS passwords:** the in-box Windows LAPS tooling (`Get-LapsADPassword`) — present on Windows 11 22H2+ and Windows 10 with the April 2023 cumulative update or later.

Because the tool acts purely as you, what you can do depends on **your AD permissions** (each delegated independently):

| To… | You need… |
|---|---|
| Read a cleartext password | Read access to the computer's LAPS password attribute |
| Decrypt an encrypted password | Membership of the configured **authorized decryptors** group (plus read access) |
| Expire a password | Write access to the computer's expiration attribute |

If you lack a permission, the tool shows a clear message — it never grants access of its own.

---

## Usage

1. Copy the published four-file folder to a domain-joined Windows machine and run `NewLapsGui.App.exe`.
2. The client-area header shows the detected domain. Type a computer's short host name and press **Query**.
3. The current password and its metadata appear. Use **Copy** (initial clear after 30 seconds, with bounded retries) or **Hide/Show** as needed.
4. To open a session on that computer, press **Remote Desktop**. After preflight succeeds, the password is copied, the username is prefilled, and the RDP sign-in prompt opens. Paste with **Ctrl+V** and do not select **Remember me**.
5. To force a change, click **Expire password now** and confirm. The old credential is masked/cleared. After the computer applies a new password on its next policy refresh, run the query again to retrieve it.

---

## Security at a glance

- **Integrated Windows authentication for all AD operations** — the tool itself never prompts
  for credentials. The optional **Remote Desktop** connect copies the *queried LAPS* password
  to the clipboard, prefills only the username, and opens the Windows Security prompt; it does
  not write the password to Credential Manager or a command line.
- **No secrets persisted by the tool** — the password lives only in memory while displayed or on
  the clipboard until ownership-checked clearing. Nothing is written to a file, **no logging**,
  no caching, and no query history. Do not select **Remember me** in the RDP prompt.
- **Clipboard privacy formats** — the secret is published only as `CF_UNICODETEXT`; ANSI/OEM
  formats are empty placeholders. Windows monitor/history/cloud exclusion formats are installed
  before the text in the same clipboard transaction, and copying fails if they cannot be set.
- **Clipboard ownership and clearing** — a random token, clipboard sequence number, and random
  identity in the exact Unicode allocation must all match before clearing. Validation and clear
  happen in one native clipboard critical section. The initial 30-second clear has bounded
  1/2/4-second retries; failed RDP launches clear immediately. Normal shutdown blocks new writes,
  cancels service operations/timers, and waits for in-flight STA attempts plus late commit/rollback/
  cleanup work to quiesce before the final ownership-checked clear. The whole shutdown path remains
  bounded to about five seconds; a still-blocked native attempt stays tracked and is never blindly
  retried or forgotten.
- **Clipboard guarantee limits** — third-party clipboard managers that ignore or bypass Windows
  formats, and crashes or forced termination that cannot run shutdown code, remain outside the
  guarantee.
- **No password history** is ever read or displayed.
- **LDAP-injection-safe** (RFC 4515 escaping), with **required LDAP signing and SASL sealing**.
- **Object-bound decryption** — encrypted Windows LAPS retrieval verifies the exact AD object,
  one successful encrypted result, and duplicate-free JSON; trusted PowerShell runs in a bounded
  Job Object with a restricted inherited-handle list.
- **Username-only RDP staging** — transactional registry records preserve or restore the prior
  hint, support overlapping sessions, and reconcile stale records on later launch/cleanup. There
  is no parent-process-exit cleanup hook and no password in the registry.
- **Current domain only**; rotation only marks the password expired (never pushes a password to a client).

---

## Building from source

Requires the .NET SDK selected by `global.json` and the .NET Framework 4.8 targeting pack (Windows only).
`NuGet.Config` uses nuget.org, and each project commits `packages.lock.json` for locked restores.

```bash
# Restore exactly the locked dependency graph
dotnet restore NewLapsGui.sln --locked-mode

# Build Release (warnings are treated as errors; no debug symbols)
dotnet build NewLapsGui.sln -c Release --no-restore -p:DebugType=None -p:DebugSymbols=false -warnaserror

# Run the Release unit tests
dotnet test NewLapsGui.sln -c Release --no-build --no-restore --filter Category!=Integration

# Build, test, publish, verify, and package the four-file release
build-release.cmd
```

`build-release.cmd` delegates to `package-release.ps1 -RunPipeline`, which holds one repository
mutex across locked restore, warning-as-error Release build, unit gate, framework-dependent
publish, verification, and packaging. The exact four-file payload is compared against both App and
testhost `bin/Release/net48` copies. ZIP entry order, external attributes, hashes, and 1980-01-01
timestamps are verified; nonzero four-part file versions are rejected. Same-version artifacts are
replaced only after verification, with rollback on failure.

Signing is optional. Set `NEWLAPS_SIGN_CERTIFICATE` to a PFX path, certificate thumbprint, or subject
and `NEWLAPS_SIGN_PASSWORD` for a password-protected PFX. Set `NEWLAPS_REQUIRE_SIGNATURE=1` to fail
unless the exe and both DLLs all have valid Authenticode signatures. Current artifacts are unsigned
unless a trusted certificate is supplied at package time; no certificate or private key is stored
in the repository.

Or just **double-click `build-release.cmd`** (repo root) to build and package the release into
`dist/` in one step.

---

## Scope

Intentionally out of scope: cross-domain/forest search, bulk operations, file export, immediate
remote rotation, any reading of LAPS password history, and **DSRM account/password retrieval or
decryption**. UI and documentation are English-only; Windows-only.

For the design and internals — architecture, LDAP details, decryption, error model, and
security — see **[docs/technical-overview.md](docs/technical-overview.md)**.
