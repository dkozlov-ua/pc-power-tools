# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

PC power tools is a manufacturer-agnostic Windows tray app (WPF, .NET 10) that switches the PC
between power profiles. A profile is a name, a colour and an ordered list of **user-written
command lines**, each run as the signed-in user or, if ticked *Admin*, as SYSTEM; the app
never calls vendor tooling (AMD, Intel, NVIDIA, Lenovo, ASUS)
itself, it only runs those commands. Profiles can be linked to the power source (AC adapter,
USB-C, battery, a UPS that lost the grid) and are switched to automatically, with a notification, when it changes.
*Admin* commands run as SYSTEM, never with the user's own administrator token: unelevated code
can change what that token reads (HKCU, the user's Documents and PowerShell modules).

Two processes: **PcPowerTools.Service** (a Windows service, LocalSystem) holds the settings,
follows the power source and runs every command (unelevated ones as the console user in their
session, *Admin* ones as SYSTEM in session 0); **PcPowerTools**
(the tray app, unelevated) shows and changes what the service does over a named pipe. The UI is
a G-Helper-style flyout by the tray (`MainWindow`: profile buttons, status) whose gear
opens a second flyout beside it (`SettingsWindow`: power source, profile settings, scripts, and a footer with Start with Windows,
updates, the data folder and Exit, which the administrator window hides; owned
by the first, and both hide once neither is active), styled with WPF's Fluent theme;
explanations sit behind (i) `InfoToggle`s. The administrator window is `SettingsWindow` alone; the flyout, the release
tooling and the tests are taken from [Display tools](https://github.com/dkozlov-ua/display-tools)
(once Gloam), whose code this mirrors closely.

It continues [PC Power Ctl](https://github.com/dkozlov-ua/pc-power-ctl), renamed at 1.0.0 with its
history. The app is "PC power tools"; files, assemblies, namespaces, the service and system names
are `PcPowerTools`, and the environment variables `PCPOWERTOOLS_*`.

**The security model is the point of the split; keep it intact.** Unelevated code (anything
running as the user) must never be able to decide what runs elevated: elevated commands, the
elevated detection command and stored scripts change only through an elevated client
(`ElevationPolicy`); elevated commands only use files only administrators can change
(`ElevatedCommandCheck`, `ProtectedPaths`) and run in a clean context (`CommandContexts`); the
service's data folder is protected (`DataFolderGuard`); nothing elevated reads or writes a
user-writable path. Never let a user-controlled environment variable, file or registry value
steer the service or the administrator window.

## Commands

The .NET 10 SDK is pinned by `global.json` (`rollForward: latestFeature`). Builds are Windows-only.

```powershell
$env:PCPOWERTOOLS_INSTANCE='dev'; dotnet run --project src/PcPowerTools.Service -- --console   # the service, in the foreground, as you
$env:PCPOWERTOOLS_INSTANCE='dev'; dotnet run --project src/PcPowerTools                         # the tray app, talking to it
dotnet test src/PcPowerTools.sln -c Release                            # full suite, UI tests included (must pass before a release)
dotnet test tests/PcPowerTools.Tests -c Release --filter "FullyQualifiedName~PowerControllerTests"   # one class
dotnet test tests/PcPowerTools.UiTests -c Release                      # the UI tests only
dotnet build src/PcPowerTools.sln -c Release -p:PcPowerToolsStrictBuild=true   # warnings-as-errors; must be clean
.\package.ps1                                                        # Releases\PcPowerTools-X.Y.Z-setup.exe (needs Inno Setup 6)
.\publish.ps1                                                        # package this commit and publish it as a GitHub release
.\scripts\New-AppIcon.ps1 -PreviewPath $env:TEMP\icon.png           # redraw src\PcPowerTools\app.ico
```

`PcPowerTools.exe --background` starts in the tray (logon, an update's relaunch).
`PcPowerTools.exe --admin` is the administrator window: the tray's *Edit as administrator* starts
it elevated (runas); it has no tray and exits when closed.
`PcPowerTools.exe --profile-set <name>` asks the service over its pipe (`ProfileCommandChannel`)
and exits with the outcome once the commands have run (4: no service answered).
`--profile-set-for <ac|usbc|battery|ups>` does the same for the profile linked to that source
(`ApplyBySource`; 2: none linked, USB-C without a detection command, or UPS with none chosen); neither changes a link.
`PcPowerTools.Service.exe --console [--data-dir d] [--client-rights use|edit|admin]` runs the
service in the foreground as the current user (development, UI tests); without `--console` it
only runs under the Service Control Manager. `--smoke --data-dir <dir>` on either executable is
the packaging check. A run without `PCPOWERTOOLS_INSTANCE` talks only to the installed service
(`ServiceClient` checks the pipe's server is the SCM's PcPowerTools process), so set an instance
for development. An *elevated* `--admin` window ignores the instance (and the simulator) by
design, so from an elevated shell it always targets the installed service.

### Test notes

- `tests/PcPowerTools.Tests`: unit tests, controller, service-core and view-model tests against
  fakes (`Support/Fakes.cs`: `FakeRunner` runs no processes, `FakePowerLine`, `FakeNotifier`,
  `Rig` = a controller and a `ServiceCore` over them with their own settings, and
  `Rig.Service`/`ServiceWith(rights)` = a `LocalPowerService` as a window with those rights sees
  it), the pipe protocol both ends in-process (`ServiceProtocolTests`), the policy and the
  permission check, real-`cmd.exe` tests of `ShellCommandRunner`, and `FlyoutWindowTests`, which
  builds the real window and saves it to `%TEMP%\PcPowerToolsFlyout.png`. Look at the UI through
  that PNG: screen capture of WPF on an HDR desktop comes out blank. A few ACL tests need an
  elevated test process and return early without one. WPF tests run in `WpfTestHost.Run`, which loads
  the app's resources first. WPF queues `OnStartup` from the `App` constructor, so it does nothing
  unless `Program.Main` set `IsStartedByMain`: the real one talks to the installed service.
- `tests/PcPowerTools.UiTests` starts `PcPowerTools.Service.exe --console --client-rights <x>` and the
  real `PcPowerTools.exe`, and drives the window with UI Automation. Fixed client rights make the
  tests behave the same from an elevated shell or not, except the `--admin` one, which returns early
  in one: elevated, that window ignores the two variables below and is the real one. Two environment variables isolate them:
  `PCPOWERTOOLS_INSTANCE=<name>` (`AppInstance`) gives both their own data folder
  (`%LOCALAPPDATA%\PcPowerTools-<name>`), mutexes, show signal, service pipe and Run value;
  `PCPOWERTOOLS_SIMULATOR=<power.json>` (`Simulator`) replaces the real power line with a file
  (`{"Online": true, "UpsGrid": true}`; `SimulatedUps` replaces the UPS listener) whose changes arrive as power status changes, and turns notifications into
  log lines (`Notification: title | text`, in the service's log). Profile commands still run for
  real, as the test's user: the tests seed ones that append to a file (`AppUnderTest.Record`).
  The console mode never covers `SessionCommandRunner` (tokens need SYSTEM): "Releases" in
  README.md has a manual check of the installed service.
- Tests run serially. Every test that puts a window on the desktop holds `DesktopLock`
  (`tests/Shared`), a named semaphore, because both test assemblies run at once under
  `dotnet test src/PcPowerTools.sln` and the flyout hides when it loses activation.
- A module initializer redirects `AppPaths` to a per-process temp folder, so tests never touch the
  real `%LOCALAPPDATA%\PcPowerTools`. Any new code that owns a path on disk must go through `AppPaths`.
- WPF tests and UI tests need an interactive desktop session.

## Architecture

Projects: `PcPowerTools.Core` (all logic, no UI) → `PcPowerTools.Service` (the service) and
`PcPowerTools` (WPF app).

- **`SettingsStore`** (in the service): settings.json in `%ProgramData%\PcPowerTools`. `Current` is
  an immutable snapshot; `TryUpdate` edits a clone, normalizes it (unique ids, valid colours,
  timeouts in range, dangling links cleared, names stripped of cmd metacharacters, script names
  of file-name-unsafe ones), writes atomically, then publishes and raises `Changed`. Every saved
  change raises `Revision`; `TryReplace` (a client's whole proposed settings) is a conflict unless
  built on the latest revision, and is judged by an `authorize` callback after normalizing. An
  unreadable file is copied aside and replaced by defaults; a newer schema makes the store
  read-only. Names and commands are stored as typed (a name being retyped may be empty).
- **Who may change what** (`ElevationPolicy`, `ClientIdentity`): a pipe client's rights come
  from its own token: elevated = `Admin`, an admin account unelevated = `Edit`, anyone else =
  `Use` (read and switch). `Edit` may change anything except what runs elevated: in each
  profile, the elevated steps (command + timeout) must be a subsequence of what they were, and a
  profile with elevated steps keeps its name (elevated commands see it); the elevated detection
  command must be unchanged; every stored script must already exist as is. The elevated
  administrator window ignores `PCPOWERTOOLS_INSTANCE`/`PCPOWERTOOLS_SIMULATOR` (`AppInstance.IgnoreEnvironment`).
- **Elevated commands**: `CommandStep.RunElevated`, `AppSettings.SourceDetectionElevated`.
  `ElevatedCommandCheck` reads a command line for the paths it uses (absolute paths, relative
  files that exist, redirect targets, the program found through cwd/PATH/PATHEXT) and refuses
  any that `ProtectedPaths` fails (an owner other than SYSTEM/Administrators/services, always,
  even with an OWNER RIGHTS entry; any allow-ACE, raw, unknown kinds failing, for a non-admin
  with write/delete/DAC rights on the path, add/delete-child on its folder, delete/DAC on
  ancestors; links followed). `CommandContexts` builds an elevated command's environment from
  SYSTEM's (the machine's alone in console mode), PATH filtered to protected folders, TEMP in
  the data folder; cwd is the scripts folder; cmd gets `/v:off`. A refusal is
  `CommandResult.Refusal`.
- **Stored scripts** (`StoredScript`, `ScriptFolder`): kept in settings.json, written to
  `<data>\scripts` on change (CRLF; BOM for .ps1), stray files deleted; `%PCPOWERTOOLS_SCRIPTS%`.
- **`PcPowerCtlImport`**: the installed service's first start copies settings.json and ups-code.dat
  from PC Power Ctl's `%ProgramData%\PcPowerCtl`, only if `ProtectedPaths` trusts them (they decide
  what runs elevated), and gives the old variables and scripts folder in them their new names. A
  console-mode service never imports. The setup, run by hand, asks to uninstall PC Power Ctl first.
  Those `PcPowerCtl` names must not change.
- **`DataFolderGuard`**: at every service start, %ProgramData%\PcPowerTools must pass
  `ProtectedPaths` (trusted owner) with no non-admin write anywhere inside and no links;
  otherwise it is moved aside and recreated (owner Administrators, protected DACL: SYSTEM/Admins
  full, Authenticated Users read, OWNER RIGHTS read; `temp` admins only), and checked again
  after creation. Entries inside owned by the user (left by an elevated process of theirs, such
  as the administrator window's log) are handed to Administrators. The pipe denies NETWORK logons and caps connections. The elevated setup's
  `/LOG` goes into this folder, never the user's.
- **`PowerController`** is the core loop. `ApplyAsync` saves the profile as active at once, then
  runs its non-blank commands in order through `ICommandRunner`, stopping at the first failure
  (notification). One apply at a time: a newer request cancels the older one between commands
  (never mid-command), so commands never interleave. `PowerStatusChanged` is debounced (2 s, as
  G-Helper does); `CheckSourceAsync` then reads the source and, only if it changed, notifies and
  applies the linked profile. A choice of any
  kind (the window, the tray menu, `--profile-set`/`--profile-set-for`) holds only until the next
  source change and never changes a link: the *Power source* settings are the only place that does. A wake
  from sleep re-applies nothing unless the source changed. A charger swap on line power raises no
  status change, so while on line power with a detection command the source is also re-read every
  30 s (`DefaultRecheckInterval`; 1 s under the simulator); reading and comparing are one step
  under the source gate, so concurrent looks never apply one change twice.
- **`PowerSourceReader`**: battery vs line power from `GetSystemPowerStatus`; on line power the
  optional user detection command decides AC vs USB-C (Windows has no generic API for that:
  `IOCTL_BATTERY_QUERY_INFORMATION`/`BatteryChargingSource` is unsupported on the machines tried).
  A failing or unrecognized command counts as AC with a visible reason.
- **UPS** (`UpsListener`, an `IUpsWatcher`; `UpsSharing.cs`): a read-only listener on
  [UPS Tools](https://github.com/dkozlov-ua/ups-tools)' network sharing, whose protocol is defined
  there (`src/UpsTools.Core/Sharing`) and ported here; `UpsSharingTests` pin the port to bytes made by
  UPS Tools. It hears the multicast announcements (UDP 47870), asks the device *holding* the UPS
  chosen in settings (`UpsKey`) for each reading over TCP, and **never announces itself**, which
  would make it a candidate for connecting to the UPS. `PowerSourceReader` turns AC into `Ups` while
  `IsGridLost`; on battery and USB-C the UPS is never looked at. When readings stop, the last known
  state holds (a deliberate choice: no switching back mid-outage); with none yet, AC. It runs as
  SYSTEM on network input, so nothing of a datagram is parsed before it proves to be from a device
  with the code. The sharing code is a secret (`UpsCodeStore`: `ups-code.dat`, DPAPI for the
  service's account): not in settings.json, which every user can read, never sent to a client,
  never logged. No code: no socket. The setup adds the firewall rule.
- **Runners**: `SessionCommandRunner` (the installed service) runs `cmd.exe /d /s /c "<command>"`
  with `CreateProcessAsUser`: an unelevated step as the console user (`WTSQueryUserToken`), in
  their session on `winsta0\default`; an elevated step as SYSTEM (a primary copy of the service's
  own token), in session 0 (`SessionContexts`); only the two pipe handles are inherited. `ShellCommandRunner` (console
  mode, tests) does the same as this process. Both: stdin at EOF, `PCPOWERTOOLS_PROFILE_NAME`,
  `PCPOWERTOOLS_POWER_SOURCE`, `PCPOWERTOOLS_REASON`, `PCPOWERTOOLS_SCRIPTS`; they wait on the process
  handle, not on the output (a child started by the command keeps it open), and kill the whole
  tree on timeout. No user signed in: an unelevated step fails to start (elevated ones still run).
- **Service** (`PcPowerTools.Service`): `ServiceRuntime` composes settings, scripts folder,
  controller, `ServiceCore` (state, updates through the policy, applies, warnings of elevated
  commands it would refuse) and `ServiceServer` (the pipe). `PowerService` (ServiceBase) forwards
  power events and sign-ins (the startup profile applies at sign-in at the console, or at start
  if someone is signed in). The process holds `Global\PcPowerTools-Service` for the setup to wait on.
- **Pipe** (`ServiceProtocol`): JSON lines; requests with ids (Hello, Subscribe, Apply,
  ApplyByName, ApplyBySource, Detect, Update, SetUpsCode), replies in any order, pushed State/Notification after Subscribe.
  The server's pipe ACL lets Authenticated Users read/write but only itself create instances, and
  it creates with FirstPipeInstance whenever none of its own is open (no squatting).
- **App** (`App.xaml.cs`) composes `RemotePowerService` (an `IPowerService` over the pipe that
  reconnects forever and shows the last state read-only meanwhile; `TryUpdate` applies a change
  to a clone, sends it with the base revision, and reapplies it on conflict), the flyout
  (`MainWindow`) and the tray icon (`TrayIcon`, Hardcodet). `MainViewModel` shows the service's
  settings and state; every control saves at once, and every saved change comes back through
  `SettingsChanged` → `Refresh` on the UI thread (a refusal too, which reverts the control).
  Controls lock by `Rights`: elevated steps, the elevated detection command and scripts are
  editable only in the administrator window. Combo boxes bind `SelectedValue` to ids; a null
  from a combo box (its item was removed) is ignored, never saved. The administrator window logs
  only into the protected data folder; it never writes a user-writable path.
- **Tray icon**: `TrayIconRenderer` draws a rounded tile in the active profile's colour with a
  plug (white or black by luminance) at run time, as an .ico of 32-bit DIBs for
  `System.Drawing.Icon`. Notifications are the tray icon's balloon, as in G-Helper.
  `scripts/New-AppIcon.ps1` draws `app.ico` from the same plug geometry
  (`PlugPath`; a bolt on a tile was too close to ups-tools' icon).

## Releases

See "Releases" in `README.md`. No CI and no code signing: `publish.ps1` builds locally and
publishes with `gh`. Bump `<Version>` in `src/PcPowerTools/PcPowerTools.csproj` (X.Y.Z, the one
version; `publish.ps1` checks it) and write `docs/release-notes/vX.Y.Z.md` first. Keep
`src/PcPowerTools.Service/PcPowerTools.Service.csproj`'s `<Version>` the same: `package.ps1` passes
the one version to both publishes, but a dev build reports its own.

- **The setup** (`installer\PcPowerTools.iss`, Inno Setup 6) installs per machine, elevated, into
  the fixed `C:\Program Files\PcPowerTools`, registers the `PcPowerTools` service with `sc.exe`, and
  relaunches the tray `runasoriginaluser`; updates land in the same folder, so the HKCU Run value
  and the Start menu shortcut never need repointing. Never change the `.iss` `AppId`. Keep the
  `.iss` ASCII; `InstallerScriptTests` pin its mutex names, service name and mutex, `/relaunch`
  switch and Run value to the C# constants.
- **`unins000.exe` beside `PcPowerTools.exe` marks an installation** (`UpdateService.IsInstallation`).
  Only an installation updates itself, turns Start with Windows on at first start, or repairs a
  stale Run value.
- **Updates happen on a click.** `UpdateService` checks `dkozlov-ua/pc-power-tools`'s latest
  release (no token: the repository must be public), downloads `PcPowerTools-X.Y.Z-setup.exe`,
  verifies GitHub's SHA-256 digest through a write-denying handle, runs it silently with
  `/relaunch=1` and exits. `publish.ps1` refuses to publish to any other repository.

## Conventions

- Work in the `main` branch directly: commit there, without feature branches or pull requests.
- Changes under `src/PcPowerTools.Core` and `src/PcPowerTools.Service` need tests, and so do view
  models; UI behaviour belongs in the UI tests. Never weaken or delete a test to make a change pass.
- Comments explain *why* and record invariants. Style follows `.editorconfig` (LF, 4-space C#,
  block-scoped namespaces). NuGet versions are central in `Directory.Packages.props`.
- Anything users' scripts depend on (the environment variables, `--profile-set` exit codes, the
  detection command's output format, how timeouts and failures behave, what an elevated command
  is refused for and runs with) is a contract: change it only deliberately, and say so in the
  release notes.
