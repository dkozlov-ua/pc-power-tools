# PC power tools

<img src="src/PcPowerTools/app_icon.png" alt="App icon" height="64">

A small Windows tray app that switches your PC between power profiles, by hand or on its own when the power source
changes: AC adapter, USB-C charger, battery, or a UPS that has lost the grid.

It works on any PC because it never touches the hardware itself. A profile is a list of commands you write, e.g. change
the [FanControl](https://getfancontrol.com) config, set the Lenovo Legion Toolkit or Armoury Crate mode, pick a Windows
power plan, or run a script. Whatever your vendor's tools can do from a command line, a profile can do.

- **Profiles**: as many as you like, each with a name, a colour and its commands. Click one to switch to it: its
  commands run in order, and the first that fails or runs past its timeout stops the rest, with a notification saying
  which one and why.
- **Power source**: pick the profile for *On AC adapter*, *On USB-C*, *On battery* and *On UPS*. When the PC switches
  source, a notification says so and the linked profile is applied. Only these settings change the links: a profile you
  pick by hand or from a script lasts until the source next changes or you next sign in.
- **USB-C chargers**: a command of yours tells them from the AC adapter (see [USB-C chargers](#usb-c-chargers)).
- **UPS**: with [UPS Tools](https://github.com/dkozlov-ua/ups-tools) watching the UPS your AC adapter is plugged into,
  losing the grid switches the profile too (see [UPS](#ups)).
- **Commands that run as administrator**, without a prompt each time, and **scripts** kept where only administrators can
  change them (see [Running as administrator](#running-as-administrator)).
- **Command line** for hotkey tools and scripts: `PcPowerTools.exe --profile-set Silent` (see
  [Switching profiles from scripts](#switching-profiles-from-scripts)).
- **Tray icon** in the active profile's colour. A click opens the panel with the profiles; a right-click opens a menu
  with them and Exit.
- **Updates**: **Check for updates** looks for a newer release here; **Update to X.Y.Z** downloads its setup, checks it
  against the SHA-256 GitHub lists for it and runs it, which updates the app and starts it again. Nothing is checked
  unless you ask.
- **Local**: no account and no telemetry.

## Requirements

- Windows 10 or 11 (x64)
- Administrator rights to install it: the profiles are kept and run by a Windows service

The .NET runtime comes with the setup.

## Install

Download `PcPowerTools-X.Y.Z-setup.exe` from [Releases](https://github.com/dkozlov-ua/pc-power-tools/releases) and run
it. It installs for the whole PC into `C:\Program Files\PcPowerTools`, with a *PC power tools* Start menu shortcut, and
registers the *PC power tools* service, which starts with Windows. Running a newer setup, or **Update** in the app,
updates that folder in place; uninstall it from Settings → Apps → *Installed apps*. The setup isn't signed, so
SmartScreen may ask you to confirm (*More info* → *Run anyway*).

**Coming from PC Power Ctl**, the name this app had before: uninstall it first (Settings → Apps → *Installed apps*),
because the two would both switch profiles. It leaves its data behind, and on its first start PC power tools copies the
profiles, scripts, links and UPS from there. Its commands and scripts get the new names of the
[environment variables](#environment-variables); script files of your own that use the old `PCPOWERCTL_` ones, and
anything that calls `PcPowerCtl.exe`, are yours to change.

## Usage

- Click the tray icon to open the panel; click it again, press Esc or click elsewhere to close it. Its gear opens the
  settings beside it: power source, the profiles' commands, scripts, *Start with Windows*, updates and Exit. Every
  change is saved at once, and the (i) buttons explain each part.
- *Start with Windows* is turned on when the app first starts.
- The service keeps the profiles, follows the power source and runs the commands, so automatic switching works without
  the tray app.
- Settings, scripts and the service's log are in `%ProgramData%\PcPowerTools` (`settings.json`, `scripts`,
  `service.log`); the folder button at the bottom of the settings opens it. The log has what each command printed and
  how it ended. The tray app's log is in `%LOCALAPPDATA%\PcPowerTools`. An uninstall leaves them all.

### Writing commands

Each command runs as if typed into a terminal (`cmd.exe`), hidden, as you, in your session, with your normal rights
unless you tick *Admin* for it:

```bat
powercfg /setactive 381b4222-f694-41f0-9685-ff5bb260df2e
start "" "C:\Tools\FanControl\FanControl.exe" -c Quiet.json
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Scripts\silent.ps1"
```

- A command must finish before the next one starts, within its timeout (60 s unless you set another). One that runs past
  it is stopped, together with everything it started. To start something that keeps running, use
  `start "" "C:\path\app.exe" args`, which returns at once: FanControl's `-c`, for one, switches the config of a running
  FanControl, but starts FanControl when it isn't running, and then never exits.
- A command fails when it exits with a code other than 0. The commands after it are skipped.
- Commands get no input: one that asks a question reads "nothing" and goes on, or fails.
- Commands without *Admin* run only while someone is signed in at the PC, as that user. With no one signed in, such a
  command fails and the profile's later commands are skipped. The startup profile (the one linked to the power source,
  or else the last one) is applied when you sign in, and when the service starts while you are signed in.

### Environment variables

Every command gets these:

| Variable | Value |
|---|---|
| `PCPOWERTOOLS_PROFILE_NAME` | The profile being applied |
| `PCPOWERTOOLS_POWER_SOURCE` | `ac`, `usbc`, `battery` or `ups` |
| `PCPOWERTOOLS_REASON` | `startup`, `manual`, `power-source` or `command-line` (`detect` for the detection command) |
| `PCPOWERTOOLS_SCRIPTS` | The scripts folder, `%ProgramData%\PcPowerTools\scripts` |

A profile's name can't hold `" % ! ^ & | < >`, so cmd reads `%PCPOWERTOOLS_PROFILE_NAME%` as plain text. Other characters
(`' ; $`) stay, so quote it with care inside a PowerShell line.

### Switching profiles from scripts

```powershell
PcPowerTools.exe --profile-set Silent         # a profile, by its name (case doesn't matter)
PcPowerTools.exe --profile-set-for battery    # the profile linked to ac, usbc, battery or ups
```

The service switches and runs the commands, so the tray app needn't be running, and anyone signed in can do it. Neither
changes the links: the next power source change switches as usual. The command returns once the profile's commands have
run, with one of these exit codes:

| Exit code | Meaning |
|---|---|
| 0 | Applied |
| 1 | Wrong arguments |
| 2 | No such profile, or none linked to that source (USB-C has none without a detection command, nor the UPS until one is chosen) |
| 3 | A command failed |
| 4 | The service didn't answer |
| 5 | Another profile was chosen meanwhile |

`PcPowerTools.exe --background` starts in the tray without opening the panel (used by *Start with Windows*), and
`PcPowerTools.exe --admin`, run as administrator, opens the administrator window.

## Running as administrator

Many firmware tools refuse to run without administrator rights. Tick **Admin** under a command and the service runs it
as administrator, with no prompt. Leave it unticked for commands that don't need it.

An *Admin* command runs as SYSTEM, the PC's own account, not as you: a program running as you can change your registry
settings, your Documents and your PowerShell modules, and anything run with your administrator rights would read those.
So an *Admin* command doesn't see your settings or folders (`%USERPROFILE%` and `%APPDATA%` are SYSTEM's), and a program
it starts shows no window. Commands that need you (your settings, a running app of yours) belong unticked.

Whatever decides what runs as administrator takes administrator rights to change; otherwise a program running as you
could use PC power tools to get them:

- **Only the administrator window changes it.** *Edit as administrator* (the shield button under *Profile settings*)
  opens it after Windows asks. There you can tick *Admin*, and change the *Admin* commands, the scripts, and the
  detection command's *Run as administrator*. The names of profiles with *Admin* commands change only there too. The
  rest can be changed in either window.
- **Only files that only administrators can change.** Before it runs an *Admin* command, the service checks every file
  and folder the command line names, the program it starts, and the folders above them. If any of them can be changed
  without administrator rights (your own folders, a tool you unpacked into `C:\Tools` as yourself, a network share), the
  command isn't run, and the window says which file and why. Install tools under `C:\Program Files`, or keep scripts in
  the app. The check reads the command line, not what the programs it starts go on to do.
- **A clean environment.** The command gets SYSTEM's environment, with `PATH` cut down to folders only administrators
  can change and `TEMP` in `%ProgramData%\PcPowerTools\temp`. It starts in the scripts folder.

### Scripts

Anything longer than a line belongs in a script under **Scripts**, in the administrator window. The service writes each
one to `%ProgramData%\PcPowerTools\scripts`, where only administrators can change it, so an *Admin* command can run it:

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File "%PCPOWERTOOLS_SCRIPTS%\silent.ps1"
call "%PCPOWERTOOLS_SCRIPTS%\fan.cmd"
```

A script needs a file name with an extension (`silent.ps1`, `fan.cmd`).

## USB-C chargers

Windows only knows whether the PC runs on line power or on battery. Which charger is plugged in is known only to the
manufacturer's firmware and tools, so PC power tools asks you: set a **USB-C detection command** under *Power source*. It
runs while the PC is on line power and prints `ac` or `usbc` (or `battery`) as its first line. Until you set one, line
power is always the AC adapter, and *On USB-C* can't be linked. *Detect* runs it at once and shows what it said.

It is usually a short script around your vendor's tool, kept under *Scripts*, e.g. `charger.ps1`:

```powershell
# Print "usbc" or "ac". Replace the test with what your PC reports.
$charger = <query your vendor's tool or WMI class here>
if ($charger -match 'USB') { 'usbc' } else { 'ac' }
```

The command is then `powershell -NoProfile -ExecutionPolicy Bypass -File "%PCPOWERTOOLS_SCRIPTS%\charger.ps1"`. Tick *Run
as administrator* if your vendor's tool needs it.

- It runs when Windows reports a power change, and every 30 seconds on line power: swapping one charger for another
  without unplugging both changes nothing Windows reports. Keep it quick.
- If it fails or prints anything else, the source counts as the AC adapter and the window says why.

## UPS

When the AC adapter is plugged into a UPS and the grid goes, Windows still sees line power. With
[UPS Tools](https://github.com/dkozlov-ua/ups-tools) watching the UPS, PC power tools can tell: on the AC adapter, the
source becomes *UPS* when the grid is lost, and the AC adapter again when it is back. On battery or USB-C the UPS is
ignored.

To set it up, turn on *Configuration → Network sharing* in UPS Tools, copy its **sharing code** into *Power source* in
the settings here, then choose the UPS from the list and a profile for *On UPS*. The UPS may be connected to UPS Tools on
this PC, on another one or on a phone. PC power tools only listens: it never connects to the UPS or takes it over.

- The switch comes as soon as UPS Tools reads the UPS (its *update period*), plus about 2 seconds.
- If the UPS stops answering (UPS Tools isn't running, or the UPS is out of its reach), the last known state holds until
  it answers again, and the settings say so. Before the first reading, it counts as on the grid.
- Without a USB-C detection command, any charger counts as the AC adapter, for the UPS too.
- The sharing code is stored encrypted for the service's account, and the window never shows it again. *Forget* deletes
  it, and the service then stops listening.
- The setup adds a Windows Firewall rule that lets the service, and only it, receive UPS Tools' announcements (UDP port
  47870) from the local network.
- If UPS Tools runs scripts that call `--profile-set-for` when the grid goes or comes back, remove them: they would
  switch profiles as well.

## Development

```
dotnet build src/PcPowerTools.sln
dotnet test src/PcPowerTools.sln -c Release          # everything, UI tests included
dotnet test tests/PcPowerTools.Tests -c Release      # the controller, the service, view models, the setup script
dotnet test tests/PcPowerTools.UiTests -c Release    # end to end: drives the app's windows
```

It needs the .NET 10 SDK, and Inno Setup 6 for the setup (`winget install JRSoftware.InnoSetup`). To run it beside an
installed copy, start the service in the foreground, then the tray app, both as the instance `dev`:

```powershell
$env:PCPOWERTOOLS_INSTANCE = 'dev'
dotnet run --project src/PcPowerTools.Service -- --console
dotnet run --project src/PcPowerTools    # in another terminal, with the same variable
```

| Path | Contents |
|---|---|
| `src/PcPowerTools` | WPF tray app (Fluent theme, tray icon, the panel, the settings, Start with Windows, updates). It runs as you, and shows and changes what the service does |
| `src/PcPowerTools.Service` | The Windows service, running as SYSTEM, and how it starts commands in your session |
| `src/PcPowerTools.Core` | Everything without UI: the profiles and settings, switching (`PowerController`), the power source, the UPS listener, who may change what (`ElevationPolicy`), the checks on *Admin* commands, the pipe between app and service |
| `tests/PcPowerTools.Tests` | Core, the service, the view models against fakes, the real windows, and the setup script against the app |
| `tests/PcPowerTools.UiTests` | End to end: starts the service in the foreground and the app, and uses it through UI Automation |
| `scripts/New-AppIcon.ps1` | Redraws the icon |
| `installer/PcPowerTools.iss` | The Inno Setup script for the setup |
| `package.ps1`, `publish.ps1` | Build the setup, publish a GitHub release: see [Releases](#releases) |

### Testing

- **Instances.** `PCPOWERTOOLS_INSTANCE=name` runs a separate copy of the app and the service: its own settings and logs
  (`%LOCALAPPDATA%\PcPowerTools-name`), single-instance signals, pipe and Start with Windows entry. It neither touches nor
  talks to the installed copy. The UI tests run as such instances.
- **Simulated power.** With `PCPOWERTOOLS_SIMULATOR` set to a JSON file, e.g. `{"Online": true, "UpsGrid": true}`, that
  file is the power line and the UPS, and notifications are only logged (see `Simulator`).
- The UI tests and the window tests need a desktop session, and the desktop to themselves while they run.

### Releases

There is no CI: a release is built and published from a local checkout.

1. Set `<Version>` to `X.Y.Z` in `src/PcPowerTools/PcPowerTools.csproj`, the version that counts, and in
   `src/PcPowerTools.Service/PcPowerTools.Service.csproj`.
2. Write the notes at `docs/release-notes/vX.Y.Z.md`, for someone deciding whether to update now. Say plainly when what
   users' scripts depend on changes: when profiles switch, how commands run, their variables, the exit codes.
3. Run all the tests, commit and push `main`.
4. Run `.\publish.ps1`. It builds the setup (`package.ps1`, which also checks that the packaged app and service start),
   creates the GitHub release with it, and confirms that GitHub's SHA-256 is that of the setup it built.

The tests run the service in the foreground as you, so they never cover how the installed one runs commands. When that
changes, install the setup and check that `whoami` in a command logs your account, and `nt authority\system` with *Admin*
ticked; that an *Admin* command naming a file of yours is refused; and that a profile is applied when you sign in and
when the charger changes.

## Inspired by

The panel by the clock, and switching with the power source, follow [G-Helper](https://github.com/seerge/g-helper) by
seerge, which does it for ASUS laptops. The panel's code, the updates and the way releases are made come from
[Display tools](https://github.com/dkozlov-ua/display-tools), which is based on
[Gloam](https://github.com/halideworks/gloam) by halideworks.

[MIT license](LICENSE.txt). [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt) lists the components the setup ships.
