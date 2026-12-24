# PC Power Ctl

A tray app for Windows that switches your PC between **power profiles**, and switches
automatically when the power source changes: AC adapter, USB-C charger, battery, or a UPS that
has lost the grid. It looks and works like [G-Helper](https://github.com/dkozlov-ua/g-helper)'s
and [Gloam](https://github.com/dkozlov-ua/gloam)'s flyout.

It works on any PC because it never touches the hardware itself. A profile is a list of
**commands you write**, run in order when you switch to it: change the
[FanControl](https://getfancontrol.com) config, set the Lenovo Legion Toolkit or Armoury Crate
mode, pick a Windows power plan, run a script. Whatever your vendor's tools can do from a
command line, a profile can do, **with administrator rights where a tool needs them**.

It comes in two parts: a Windows service (*PC Power Ctl*, running as SYSTEM) that keeps the
profiles, follows the power source and runs the commands in your session, and the tray app,
which runs as you and shows and changes what the service does.

## What it does

- **Profiles.** As many as you like, each with a name, a colour and its commands. Click one to
  switch to it; its commands run in order, and the first that fails or runs past its timeout
  stops the rest (you get a notification saying which one and why).
- **Power source links.** Pick the profile for *On AC adapter*, *On USB-C*, *On battery* and
  *On UPS*.
  When the PC switches source, you get a notification and the linked profile is applied. Only
  these settings change the links: a profile you pick by hand, or set with `--profile-set` or
  `--profile-set-for`, stays only until the source next changes (or you next sign in).
- **Tray icon in the profile's colour**, so you can see the active profile at a glance.
  Right-click for the profile menu. A click opens the flyout with the profile buttons; its
  **gear** opens the settings beside it (power source, profiles' commands, scripts, and the app's own
  options, updates and Exit), as in
  G-Helper. The (i) buttons there explain each part.
- **Commands that run as administrator**, without a prompt each time, and **scripts** kept
  where only administrators can change them. See [Running as administrator](#running-as-administrator).
- **Start with Windows**, and updates from GitHub Releases on a click.
- **A command line** for hotkey tools and scripts: `PcPowerCtl.exe --profile-set Silent`.

## Install

Download `PcPowerCtl-X.Y.Z-setup.exe` from the
[latest release](https://github.com/dkozlov-ua/pc-power-ctl/releases/latest) and run it. It
installs for the whole PC into `C:\Program Files\PcPowerCtl`, so Windows asks for administrator
rights, and registers the *PC Power Ctl* service, which starts with Windows. The setup isn't
signed, so SmartScreen may ask first: *More info*, then *Run anyway*. A first start of the tray
app turns *Start with Windows* on for you.

Updates: *Check for updates* at the bottom of the settings (Windows asks for administrator rights).
Uninstall from Settings > Apps > Installed apps; your profiles, scripts and the service's log
stay in `%ProgramData%\PcPowerCtl`.

Coming from 1.x, which installed per user into `%LOCALAPPDATA%\Programs\PcPowerCtl`: uninstall
it first. Its profiles are not carried over.

## Writing commands

Each command runs as if typed into a terminal (`cmd.exe`), hidden, as you, in your session,
with your normal rights unless you tick *Admin* for it:

```bat
powercfg /setactive 381b4222-f694-41f0-9685-ff5bb260df2e
start "" "C:\Tools\FanControl\FanControl.exe" -c Quiet.json
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Scripts\silent.ps1"
```

FanControl's `-c` switches the config of a running FanControl, but starts FanControl when it
isn't running, and then never exits; `start ""` makes the command return at once either way.
The command lines of Lenovo Legion Toolkit and other tools vary by version: check their
documentation for the exact switches.

- A command **must finish** before the next one starts, within its timeout (60 s unless you set
  another). A command that runs past it is stopped, together with everything it started. To
  start something that keeps running, use `start "" "C:\path\app.exe" args`, which returns at
  once.
- A command **fails** when it exits with a code other than 0. The commands after it are skipped.
- Commands get no input: one that asks a question reads "nothing" and goes on (or fails).
- Unticked commands run only while someone is signed in at the console, as that user (with no
  one signed in, such a command fails and the profile's later commands are skipped). The startup
  profile (the one linked to the power source, or else the last one) is applied when you sign
  in, and when the service starts while you are signed in.
- Every command sees these environment variables:

  | Variable | Value |
  |---|---|
  | `PCPOWERCTL_PROFILE_NAME` | the profile being applied |
  | `PCPOWERCTL_POWER_SOURCE` | `ac`, `usbc`, `battery` or `ups` |
  | `PCPOWERCTL_REASON` | `startup`, `manual`, `power-source` or `command-line` (`detect` for the detection command) |
  | `PCPOWERCTL_SCRIPTS` | the scripts folder, `%ProgramData%\PcPowerCtl\scripts` |

  A profile's name can't hold `" % ! ^ & | < >`, so cmd reads `%PCPOWERCTL_PROFILE_NAME%` as plain
  text. Other characters (`' ; $`) stay, so quote it with care inside a PowerShell line. The name
  of a profile with commands that run as administrator is changed only in the administrator window.

What each command printed, and how it ended, is in the service's log,
`%ProgramData%\PcPowerCtl\service.log` (the folder button at the bottom of the settings opens that folder).

## Running as administrator

Many firmware tools refuse to run without administrator rights. Tick **Admin** under a command
and the service runs it as administrator, with no prompt. Commands that don't need it should
stay unticked.

An *Admin* command runs as **SYSTEM**, the PC's own account, not as you: a program running as
you can change your registry settings, your Documents and your PowerShell modules, and anything
run with your administrator rights would read those. So an *Admin* command doesn't see your
settings or folders (`%USERPROFILE%` and `%APPDATA%` are SYSTEM's), and it runs hidden, in the
background session: a program it starts shows no window. Tools that need you (your settings, a
running app of yours) belong in unticked commands.

Anything that decides what runs as administrator takes administrator rights to change, or a
program running as you could use PC Power Ctl to get them:

- **Only the administrator window changes it.** The tray's window shows commands that run as
  administrator, and the scripts, but can't change them. *Edit as administrator* (the shield
  button under *Profile settings*, in the settings) opens the administrator window, which is the
  settings alone, after Windows asks; there you
  can tick *Admin*, write and change those commands, the detection command's *Run as
  administrator*, and the scripts. Names, colours, links and the other commands can be changed
  in either window.
- **Only files only administrators can change.** Before it runs a command as administrator, the
  service checks every file and folder the command line names, and the program it starts (found
  as `cmd.exe` would find it), together with the folders above them. If any of them can be
  changed without administrator rights (your own folders, a tool you unpacked into
  `C:\Tools` as yourself, a network share), the command isn't run and the window says which
  file and why. Install tools under `C:\Program Files`, or keep scripts in the app (below).
  This check reads the command line, not what the programs it starts go on to do.
- **A clean environment.** A command run as administrator gets SYSTEM's environment, with
  `PATH` cut down to folders only administrators can change and `TEMP` in
  `%ProgramData%\PcPowerCtl\temp`. It starts in the scripts folder.

### Scripts

Anything longer than a line belongs in a script under **Scripts**. The service writes each one
to `%ProgramData%\PcPowerCtl\scripts`, where only administrators can change it, so a command run
as administrator can run it safely:

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File "%PCPOWERCTL_SCRIPTS%\silent.ps1"
call "%PCPOWERCTL_SCRIPTS%\fan.cmd"
```

A script needs a file name with an extension (`silent.ps1`, `fan.cmd`). Scripts are added and
changed in the administrator window.

## USB-C chargers

Windows only knows whether the PC runs on line power or on battery. Which charger is plugged in
is known only to the manufacturer's firmware and tools, so PC Power Ctl asks you: set a **USB-C
detection command** under *Power source*. It runs when the PC is on line power and prints `ac`
or `usbc` (or `battery`) as its first line. Until you set one, line power is always the AC
adapter, and *On USB-C* can't be linked. *Detect* runs it at once and shows what it said.

It runs when Windows reports a power change, and also every 30 seconds while the PC is on line
power: swapping one charger for another without unplugging both (plugging the AC adapter in
beside a USB-C monitor) changes nothing Windows reports, so a switch like that is found within
30 seconds. Keep the command quick; a failing one is logged once, not every 30 seconds.

A detection command is usually a short script around your vendor's tool, for example:

```powershell
# C:\Scripts\charger.ps1 - print "usbc" or "ac". Replace the test with what your PC reports.
$charger = <query your vendor's tool or WMI class here>
if ($charger -match 'USB') { 'usbc' } else { 'ac' }
```

and the command is `powershell -NoProfile -ExecutionPolicy Bypass -File "%PCPOWERCTL_SCRIPTS%\charger.ps1"`
with the script kept under *Scripts*. Tick *Run as administrator* if your vendor's tool needs it.
If it fails or prints anything else, the source counts as AC and the window says why.

## UPS

When the AC adapter is plugged into a UPS and the grid goes, Windows still sees line power. With
[UPS Tools](https://github.com/dkozlov-ua/ups-tools) watching the UPS, PC Power Ctl can tell:

- On the **AC adapter**, the source becomes **UPS** when the UPS loses the grid, and the AC
  adapter again when the grid is back.
- On **battery** or **USB-C**, the UPS is ignored. Plugging the AC adapter in during an outage
  goes straight to the UPS's profile.

To set it up, turn on *Configuration > Network sharing* in UPS Tools, copy its **sharing code**
into *Power source* in PC Power Ctl's settings, then choose the UPS from the list and a profile
for *On UPS*. The UPS may be connected to UPS Tools on this PC, on another one or on a phone: the
service hears which device has it and reads it through that one. It only listens. It never
connects to the UPS and never takes it over from UPS Tools.

- The switch comes as soon as UPS Tools reads the UPS (its *update period*), plus about 2 seconds.
- **If the UPS stops answering** (UPS Tools isn't running, the UPS is out of its reach), the last
  known state holds until it answers again, and the settings say so. So a PC on the UPS's profile
  stays on it even if the grid comes back meanwhile. Before the first reading, it counts as on
  the grid.
- Without a USB-C detection command, any charger counts as the AC adapter, for the UPS too.
- The sharing code is stored encrypted for the service's account, and the window never shows it
  again. *Forget* deletes it, and the service then stops listening.
- The setup adds a Windows Firewall rule that lets the service, and only it, receive UPS Tools'
  announcements (UDP port 47870) from the local network.

If UPS Tools runs `PcPowerCtl.exe --profile-set-for` scripts when the grid goes or comes back,
remove them: they would switch profiles as well.

## Command line

```
PcPowerCtl.exe                          open the window (of the app already running, if one is)
PcPowerCtl.exe --background             start in the tray only
PcPowerCtl.exe --admin                  the administrator window (run it as administrator)
PcPowerCtl.exe --profile-set <name>     switch to a profile and wait for its commands
PcPowerCtl.exe --profile-set-for <src>  the same for the profile linked to ac, usbc, battery or ups
```

`--profile-set` takes a profile's name (case doesn't matter) and asks the service, which runs
the commands; the tray app needn't be running. Anyone signed in can switch profiles. Its exit
code: `0` applied, `1` bad arguments, `2` no such profile, `3` a command failed, `4` the
service didn't answer, `5` another profile was chosen meanwhile.

`--profile-set-for` switches to the profile linked to a power source (`ac`, `usbc`,
`battery` or `ups`; `usb-c`, `typec` and `type-c` work too), as if the PC had switched to it, without
changing which profile is linked: say, the battery's profile while plugged in. Its exit codes
are the same; `2` means no profile is linked to that source (USB-C has none without a detection
command, nor the UPS until one is chosen). Neither command changes the links: the next power source change switches as usual.

## Building

The .NET 10 SDK and, for the setup, Inno Setup 6. See [CLAUDE.md](CLAUDE.md) for the layout and
[RELEASE.md](RELEASE.md) for releases.

```powershell
# The service in the foreground, as you, then the tray app talking to it: both as instance "dev",
# so neither meets an installed copy.
$env:PCPOWERCTL_INSTANCE = 'dev'
dotnet run --project src/PcPowerCtl.Service -- --console
dotnet run --project src/PcPowerCtl
dotnet test src/PcPowerCtl.sln -c Release
.\package.ps1
```
