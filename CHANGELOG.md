# Changelog

All notable changes to NewLAPS GUI are documented here.
Format based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versioning follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [Unreleased]

---

## [3.0.0] — 2026-08-26

### Added

- **Remote Desktop connect** — a new **Remote Desktop** button launches the in-box `mstsc.exe`
  against the queried computer and signs in with the displayed LAPS account and password.
  On clients that allow saved credentials the sign-in is **silent**: the connector stages
  exactly the state the client's own "Remember me" writes — a `TERMSRV/<host>` **Domain
  Password** credential (Enterprise persistence, user name `<computer>\<account>`, written
  via the Credential Manager API so the password travels as an in-memory blob, never on a
  command line) plus the per-server `UsernameHint` registry value — and removes it again
  when the session ends. On clients running **Windows Defender Credential Guard** the OS
  blocks saved credentials by design; the tool then stages **nothing** (so the unavoidable
  prompt's "Remember me" stays unchecked at every stage), shows the exact user name to type,
  and copies the password for a Ctrl+V paste (clipboard auto-clears in 30 s). Either way a
  displaced pre-existing credential is captured first and restored, and anything a manually
  checked "Remember me" wrote is removed when the session ends — a rotated LAPS password is
  never left remembered. New error codes `RdpClientUnavailable` /
  `RdpCredentialStoreFailed`.
- **Leading search icon in the computer-name input** — a `Segoe Fluent Icons` magnifying-glass
  glyph (`U+E721`) now anchors the caret at the left edge of the focused empty field, eliminating
  the WPF text-view inset gap that previously made the caret appear to float or embed inside the
  placeholder text. The placeholder hint (`e.g. PC001`) is shown only while the box is empty and
  unfocused; on focus the icon takes over as the visual left anchor.
- **Result-card enter animation** — each successful query triggers a 180 ms fade-in + 4 px upward
  slide (ease-out quadratic) on the result card, giving a perceptible "result arrived" cue.
- **`AsyncRelayCommand.onError` hook** — unexpected exceptions escaping an async command body are
  now routed to a ViewModel handler that resets `IsBusy` and shows a generic error status, instead
  of being silently swallowed (which left the UI stuck on "Querying…" with no feedback).
- **LDAP connection timeout** — `LdapConnection.Timeout` is set to 30 seconds so an unresponsive
  domain controller cannot hang a bind, search, or modify call indefinitely.
- **`build-release.cmd` version-read failure guard** — if the PowerShell FileVersion read fails the
  script now aborts with `[ERROR]` instead of silently stamping the package with a stale fallback.
- **`build-release.cmd` unit-test quality gate** — the script now runs the unit-test suite
  (integration tests excluded) before publishing and aborts without packaging when any test
  fails.

### Changed

- **Icon redesigned** — replaced the navy-shield + gold-key gradient mark with a flat, bold
  silhouette in the single brand blue (`#0F6CBD` / `#0E4775`), matching the Fluent accent used
  throughout the window. The literal key is replaced by an abstract white keyhole (punched circle +
  tapered slot). Margins are vertically and horizontally symmetric. The `.ico` is regenerated with
  six frames (16 / 20 / 24 / 32 / 48 / 256 px); the 16 and 20 px frames drop the tapered slot so the
  mark reads as a clean blue shield with a white dot at title-bar and taskbar sizes.
- **Header restructured** — the in-content title ("LAPS Password Viewer") that duplicated the window
  title bar is removed. The header now shows a kicker line (`DOMAIN  UHN.CA`, upper-case, 12 pt
  SemiBold) above a task title (`Local admin password`, 20 pt SemiBold). The kicker and title are
  left-aligned on the 24 px grid; the old right-justified chip and its dead centre gap are gone.
- **Card row rhythm unified** — the Password row's bottom margin is changed from 12 to 8, matching
  all other rows (Account / Expires / Source / Computer), so the vertical rhythm inside the card is
  consistent.
- **Card label column right-aligned** — the key column is changed from a fixed 90 px left-aligned
  width to `Auto` with `HorizontalAlignment="Right"`, producing a tidy colon-style table where the
  key/value gap is constant regardless of label length.
- **Card elevation** — the card background is changed from `#FBFBFB` to pure white (`#FFFFFF`) and a
  `DropShadowEffect` (BlurRadius 12, ShadowDepth 2, Opacity 0.06) is added, giving the card real
  Fluent card-on-surface elevation instead of looking pasted onto the `#F3F3F3` window.
- **Status-line icon column** — changed from a fixed 20 px width to `Auto`, so when the severity
  icon is collapsed (neutral / busy states) the status text returns to the 24 px left grid instead
  of being permanently indented by a dead column.
- **Query-row inner spacing** — the label-to-field gap is changed from 12 to 8, matching the
  field-to-button gap for symmetric inner spacing.
- **Distinguished-name line wrapping** — `FormatDn()` now replaces spaces inside RDN values with
  non-breaking spaces (U+00A0) and appends a normal space after each comma (RFC 4514 readable form)
  as the wrap point. This replaces the previous zero-width-space approach, which could render as a
  visible `.notdef` glyph in some WPF font-fallback paths.
- **Action verb unified to "expire"** — the Rotate button label, confirmation-dialog title and body,
  success status message, error status message, README, and technical overview now all use the verb
  "expire" / "Expire password now" consistently, matching what the tool actually does (marks the
  password expired in AD; the client changes it on its next refresh). Code-level symbol names
  (`RotateCommand`, `RotatePasswordAsync`, `RotateAccessDenied`) are unchanged as they are
  domain-layer identifiers.
- **`Directory.Build.props` analyzer policy** — the `EnableNETAnalyzers` switch is kept `false`
  with a detailed comment explaining the empirical finding: on the net48 target the SDK built-in
  analyzers do not run from the switch alone, and explicitly referencing the
  `Microsoft.CodeAnalysis.NetAnalyzers` package attaches the analyzer DLLs to csc but they produce
  zero diagnostics (a positive control `42.ToString()` did not fire CA1305 under
  `AnalysisMode=AllEnabledByDefault`), proving the analyzers fail silently on this Roslyn/SDK
  combination. The quality gate is therefore carried by warnings-as-errors (compiler + nullable),
  the 135 unit tests, and manual review.
- **Scope: alternate-credential logon for the RDP path is now in scope** — the Remote Desktop
  connect feature intentionally extends the tool's documented scope (it signs in with the
  queried LAPS credential, not the operator's own); the README and technical-overview
  security sections were updated accordingly.

### Fixed

- **Caret embedding inside placeholder text** — the root cause was that WPF's custom TextBox
  template places the caret inside `PART_ContentHost`'s text view, which has an internal left inset
  that cannot be removed from XAML. When the placeholder `TextBlock` was visible during focus, the
  caret landed one glyph-width to the right of the placeholder's left edge, appearing to sit inside
  the hint text. Fixed by adding a leading search icon as the fixed-position left anchor and hiding
  the placeholder on focus, so the caret-to-icon gap is governed by layout (immune to the text-view
  inset) rather than by overlaying two elements that can never pixel-align.
- **Header visual weight after title removal** — removing the duplicated in-content title left the
  header as a single small grey kicker with no type-size contrast. Fixed by adding a non-redundant
  task title ("Local admin password") that states the tool's job without repeating the window title.

### Tests

- **135 unit tests** (was 114) — added Remote Desktop connect coverage: `MainViewModel`
  connect behaviour (credential pass-through, status mapping for both new error codes, no-op
  without a result, most-recent-query wins, works while the password is hidden, Credential
  Guard fallback copies the password), the `RdpSessionTarget` naming helpers (TERMSRV
  target, local-account user name, mstsc arguments, unsafe-token rejection, target-name
  inverse), and the two new `StatusMessages` mappings.
- **114 unit tests** (was 113) — added `Query_WrapsDnAtCommas_NotInsideRdnValues` verifying that
  spaces inside RDN values become non-breaking and commas gain a trailing space as the wrap point.
- Updated existing assertions for the new `DomainDisplay` format (`DOMAIN  CORP.LOCAL` /
  `NOT DOMAIN-JOINED` / `DOMAIN UNAVAILABLE`), the new DN format (comma-space separated), and the
  new rotation success status string.

---

## [2.0.0] — 2026-06-05

### Changed

- Product version bumped from 1.0.0 to 2.0.0 in `Directory.Build.props`.

---

## [1.0.0] — 2026-06-04

### Added

- **Accessibility and focus polish pass** — semantic status severity (Success / Error / None) with
  colour + icon dual-coding; polite live-region re-announcement via `AutomationEvents.LiveRegionChanged`;
  `AutomationProperties.Name` on the password field ("Password hidden" when masked, cleartext when
  revealed); `Label` with `Target` for the computer-name field (Alt+N); access-key underscores on
  all buttons (Alt+Q / Alt+C / Alt+S / Alt+H / Alt+R); self-drawn Fluent focus rings replacing the
  legacy dotted adorner; destructive confirmation dialog defaults focus to Cancel.
- **Double-clickable `build-release.cmd`** — builds the Release publish and packages it into
  `dist/NewLapsGui-v<version>.zip` in one step.
- **MIT LICENSE** and README screenshot.
- Product version set to 1.0.0; `dist/` added to `.gitignore`.

---

## [0.9.0] — 2026-06-03

### Added

- **Disambiguating monospace password font** — Cascadia Mono / Consolas with `Typography.SlashedZero`
  so look-alike characters (I/l/1, O/0/o) are easy to read at 18 pt.

### Fixed

- **Header overlap** — corrected the header grid layout so the title and domain chip no longer
  overlap on narrow window widths.
- **Fluent 2 styling pass** — hand-rolled light-theme token set (brand accent, neutral surfaces,
  strokes, text ramp, semantic status colours) and control templates (accent / secondary / danger
  buttons, rounded text box with focus underline, card border) matching the Fluent 2 design
  language without any third-party UI library.

---

## [0.8.0] — 2026-06-02

### Changed

- **Re-platformed from WinUI 3 / .NET 8 to WPF / .NET Framework 4.8** — the published output drops
  from ~82 MB (self-contained single-file) to ~105 KB (framework-dependent exe + 2 DLLs + .config).
  The in-box .NET Framework 4.8 runtime on Windows 10/11 means nothing extra is bundled or
  installed. All UI, MVVM primitives, and composition root were rewritten for WPF; the hand-styled
  Fluent 2 theme replaces the WinUI 3 controls.

---

## [0.7.0] — 2026-06-01

### Changed

- **Child-process PowerShell decryptor** — encrypted Windows LAPS decryption now invokes the in-box
  `Get-LapsADPassword` cmdlet through `powershell.exe` as a child process (environment-variable
  injection-safe), instead of hosting the PowerShell engine in-process. This removes the
  `System.Management.Automation` dependency from the deliverable.
- **AI runtime stripped from packaging** — the self-contained publish is trimmed further, reducing
  the single-file exe from ~99 MB to ~82.6 MB (pre-WPF re-platforming).

---

## [0.6.0] — 2026-05-31

### Changed

- **Compressed single-file publish** — `PublishTrimmed` and compression reduce the self-contained
  exe from ~250 MB to ~99 MB.

---

## [0.5.0] — 2026-05-30

### Added

- **Packaging module** — self-contained single-file win-x64 exe build pipeline; quality gate
  (`dotnet build -warnaserror` + `dotnet test`) green.

---

## [0.4.0] — 2026-05-29

### Added

- **UI (MVVM) module** — `MainViewModel` with full unit-test coverage (mocked services + fake
  scheduler); `MainWindow` binding-only view; WPF UI services (`ClipboardService`, `DialogService`,
  `DelayScheduler`); `StatusMessages` error-code-to-English mapping; hand-rolled `ObservableObject`
  + `RelayCommand` / `AsyncRelayCommand` MVVM primitives (no NuGet MVVM library).

---

## [0.3.0] — 2026-05-28

### Added

- **Decryptor module** — `WindowsLapsPowerShellDecryptor` invoking the in-box LAPS tooling;
  `LapsDecryptorErrorMapper` with unit tests; `ParseDecryptedPasswordJson` with security tests
  verifying diagnostics never echo the password.

---

## [0.2.0] — 2026-05-27

### Added

- **Directory (LDAP) module** — `LdapDirectoryService` using `System.DirectoryServices.Protocols`
  with integrated Windows authentication (serverless bind, `AuthType.Negotiate`);
  `LdapErrorMapper` with unit tests; `NetGetJoinInformation` P/Invoke for domain-join detection;
  RFC 4515 filter escaping via `LdapFilterEscaper`.

---

## [0.1.0] — 2026-05-26

### Added

- **LAPS Service module** — `LapsService` orchestrating directory + decryptor + parser with source
  precedence (Windows encrypted > Windows cleartext > Legacy); full unit-test coverage for all
  branches and error propagation paths.

---

## [0.0.1] — 2026-05-25

### Added

- **Core contracts** — `Result` / `Result<T>`, `LapsErrorCode` enum, `LapsSource` enum, DTOs
  (`DomainInfo`, `ComputerLapsAttributes`, `LapsCredential`, `LapsPasswordInfo`), interfaces
  (`IDirectoryService`, `ILapsDecryptor`, `IWindowsLapsJsonParser`, `ILapsService`),
  `WindowsLapsJsonParser`, `FileTimeConverter`, `LdapFilterEscaper`, `IsExternalInit` polyfill.
- **Solution setup** — four-project solution (`Core`, `Infrastructure`, `App`, `Tests`);
  `Directory.Build.props` with nullable reference types, warnings-as-errors, deterministic build;
  xUnit + NSubstitute + coverlet.msbuild test infrastructure.
- **Design documentation** — initial design docs, technical overview, assets (icon SVG/ICO), and
  project instructions.
