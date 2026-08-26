# NewLAPS GUI

A tiny, no-install Windows desktop tool for retrieving and force-rotating the **local
administrator password** of a domain-joined Windows computer from on-premises **Active
Directory** — for both **Legacy LAPS** and **Windows LAPS**, in cleartext or encrypted form.

It authenticates as the **currently logged-on Windows user** (no credentials are ever entered
or stored), and ships as a ~105 KB executable that runs on the in-box .NET Framework — copy it
and run, no installer.

![NewLAPS GUI showing a retrieved Windows LAPS password](docs/images/screenshot.png)

---

## Features

**Password retrieval**
- 🔎 Look up a computer by **short host name** (e.g. `PC001`); `Enter` or the **Query** button runs the lookup.
- 🌐 **Auto-detects the current domain** — you never type a domain name. If the machine isn't domain-joined, the query controls are disabled with a clear notice.
- 🧭 Supports **Legacy LAPS** (`ms-Mcs-AdmPwd`) and **Windows LAPS** (`msLAPS-*`), in both **cleartext** and **encrypted** form, and automatically picks the right source (Windows LAPS takes precedence over Legacy).
- 🔓 **Decrypts encrypted Windows LAPS** passwords using the in-box official Windows LAPS tooling and your own AD identity — no custom cryptography.

**Result display**
- Shows the **password** plus useful metadata: **Account**, **Expires** (in local time; "Expired" / "Never"), **Source** (e.g. *Windows LAPS (encrypted)*), and the located computer's **distinguished name** so you can confirm the right object was found.
- 🔡 The password is rendered in a **large, disambiguating monospace font** (with a slashed zero) so look-alike characters — `I`/`l`/`1`, `O`/`0`/`o` — are easy to read.

**Password handling**
- 👁 **Show / Hide** toggle (the password is shown in cleartext immediately after a successful query).
- 📋 **Copy** to clipboard, with **automatic clear after 30 seconds** — and a *compare-before-clear* so it never wipes something you copied afterwards.
- 🙈 **Masks the previous password automatically** when you start a new query. No idle timer — it stays visible until the next query or until you hide it.

**Remote Desktop**
- 🖥 **Remote Desktop** — one click launches the in-box RDP client (`mstsc.exe`) against the queried computer, **signed in silently with the displayed LAPS account and password** (NLA-compatible; no credential prompt, no "Remember me"). The credential is staged in the Windows Credential Manager only for the lifetime of the session and removed when it ends — nothing is ever remembered, since LAPS passwords rotate. On PCs with **Windows Defender Credential Guard** the OS blocks saved credentials by design; the tool then stages nothing (so the prompt's "Remember me" stays unchecked), tells you the exact user name to type, and copies the password for a one-keystroke paste (Ctrl+V, clipboard auto-clears in 30 s). The target computer must have Remote Desktop enabled.

**Rotation**
- 🔁 **Expire password now** marks the password expired in AD (Legacy or Windows LAPS). The client changes its password on its next policy refresh — the tool never contacts the target machine.
- ✅ Always asks for **confirmation** first.

**Design & distribution**
- 🎨 Clean **Fluent**-styled single window with a status line for progress and clear, plain-English error messages.
- 📦 **No install**: a self-contained folder of just the exe + two small DLLs (~105 KB total), running on the in-box .NET Framework 4.8.

---

## Requirements

- **Windows 10 (1809+) or Windows 11**, **joined to the domain** that contains the target computers.
- **.NET Framework 4.8** — already part of Windows 10/11 (nothing to install).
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

1. Copy the published folder (`NewLapsGui.App.exe` + the two DLLs) to a domain-joined Windows machine and run the exe.
2. The title bar shows the detected domain. Type a computer's short host name and press **Query**.
3. The current password and its metadata appear. Use **Copy** (auto-clears in 30 s) or **Hide/Show** as needed.
4. To open a session on that computer, press **Remote Desktop** — the RDP client signs in with the displayed account and password; the staged credential is removed when the session ends.
5. To force a change, click **Expire password now** and confirm. The computer applies a new password on its next refresh.

---

## Security at a glance

- **Integrated Windows authentication for all AD operations** — the tool itself never prompts
  for credentials. The optional **Remote Desktop** connect transiently stages the *queried
  LAPS* credential in the Windows Credential Manager (as an in-memory blob via the credential
  API — never on a command line) for the lifetime of the session, and removes it when the
  session ends; any credential it displaced is restored.
- **No secrets persisted** — the password lives only in memory while shown; the RDP credential
  exists only in the Credential Manager while its session runs. Nothing is written to a file,
  **no logging**, no caching, no query history.
- **No password history** is ever read or displayed.
- **LDAP-injection-safe** (RFC 4515 escaping) and **command-injection-safe** decryption.
- **Current domain only**; rotation only marks the password expired (never pushes a password to a client).
- Clipboard auto-clears after 30 seconds.

---

## Building from source

Requires the .NET SDK and the .NET Framework 4.8 targeting pack (Windows only).

```bash
# Build (warnings are treated as errors)
dotnet build NewLapsGui.sln -warnaserror

# Run the unit tests
dotnet test NewLapsGui.sln --filter Category!=Integration

# Produce the no-install release (exe + 2 DLLs, ~105 KB)
dotnet publish src/NewLapsGui.App -c Release -p:DebugType=none
# output: src/NewLapsGui.App/bin/Release/net48/publish/
```

Or just **double-click `build-release.cmd`** (repo root) to build and package the release into
`dist/NewLapsGui-v<version>.zip` in one step.

---

## Scope

Intentionally out of scope: cross-domain/forest search, bulk
operations, file export, immediate remote rotation, and any reading of LAPS password history.
UI and documentation are English-only; Windows-only.

For the design and internals — architecture, LDAP details, decryption, error model, and
security — see **[docs/technical-overview.md](docs/technical-overview.md)**.
