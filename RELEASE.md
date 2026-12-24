# Release runbook

PC Power Ctl ships as an Inno Setup setup, `PcPowerCtl-X.Y.Z-setup.exe`, on this repository's
(`dkozlov-ua/pc-power-ctl`) GitHub Releases. It installs into one fixed folder, and every later setup replaces that folder in
place. There is no CI release and no code signing: releases are built and published from a
local checkout, the way [Gloam](https://github.com/dkozlov-ua/gloam) and
[G-Helper](https://github.com/dkozlov-ua/g-helper) do it.

Building needs the .NET SDK and Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

## How it fits together

- **`package.ps1`** stages `Releases\PcPowerCtl-X.Y.Z\` (a self-contained, multi-file
  `dotnet publish` of `src\PcPowerCtl` and `src\PcPowerCtl.Service` into one folder, README,
  LICENSE and THIRD_PARTY_NOTICES), checks it with `scripts\Test-PublishOutput.ps1` (including a
  launch smoke test of each executable), then compiles `installer\PcPowerCtl.iss` over it into
  `Releases\PcPowerCtl-X.Y.Z-setup.exe`.
- **`publish.ps1`** checks that the release can go out, runs `package.ps1`, creates the
  release with `gh release create` (which also creates the tag on GitHub), and confirms that
  GitHub's SHA-256 of the asset matches the setup it built.
- **`installer\PcPowerCtl.iss`** installs for the whole machine, with an administrator prompt,
  into `C:\Program Files\PcPowerCtl`, registers and starts the `PcPowerCtl` service
  (`PcPowerCtl.Service.exe`, LocalSystem, automatic start, restarted if it fails), adds a
  firewall rule for it (inbound UDP 47870 from the local network: UPS Tools' announcements), and adds a
  *PC Power Ctl* Start menu shortcut and an entry in Settings > Apps > Installed apps. Before it
  replaces files it waits for the tray and the administrator window to exit (on their
  single-instance mutexes; run by hand, it asks you to exit them) and stops the service, waiting
  until its process is gone (on the mutex that process holds). Uninstalling also stops and
  removes the service and its firewall rule, and removes the Start with Windows registration when it points into the
  installation. Its header has the details.
- **Check for updates** in the settings' footer reads the repository's latest release. It
  offers the release when the `vX.Y.Z` tag is newer than the running version and the release
  carries `PcPowerCtl-X.Y.Z-setup.exe` with a GitHub digest. *Update to X.Y.Z* downloads the
  setup into `%LOCALAPPDATA%\PcPowerCtl\Updates`, checks it against that SHA-256, and runs it
  with `/SILENT /SUPPRESSMSGBOXES /NORESTART /relaunch=1`. Then the app exits. The setup asks
  Windows for administrator rights (it starts unelevated and elevates itself), replaces the
  files **in the same folder**, restarts the service, and starts the tray again as the user
  (`runasoriginaluser`), not elevated. Its log is
  `%LOCALAPPDATA%\PcPowerCtl\Updates\PcPowerCtl-setup.log`. See `UpdateService`.
- **An installation** is a folder with the setup's `unins000.exe` beside `PcPowerCtl.exe`. Only an
  installation updates itself or takes over the Start with Windows registration; a dev run is
  told to install the release instead.

The repository the app checks is `UpdateService.UpdateRepo`. `publish.ps1` refuses to
publish anywhere else, because releases published elsewhere would never be found.

**The repository must be public for the check to work.** The check sends no token, and
GitHub answers a private repository's release request with 404. The app says exactly that.

## Cutting a release

1. Make sure `main` has everything to ship and these pass:
   - `dotnet test src/PcPowerCtl.sln -c Release`
   - `dotnet build src/PcPowerCtl.sln -c Release -p:PcPowerCtlStrictBuild=true`
2. Pick `X.Y.Z` and set `<Version>` in `src\PcPowerCtl\PcPowerCtl.csproj` to it. The app compares
   releases by these three numbers only.
3. Write the notes at `docs\release-notes\vX.Y.Z.md` (see below).
4. Commit and push `main`.
5. Publish:
   ```powershell
   .\publish.ps1
   ```
   Before building anything, it refuses on a dirty tree (untracked files included), a HEAD
   that is not on `origin/main`, a `<Version>` that disagrees, missing notes, or a release or
   tag of that version that already exists. It needs `gh` signed in with push rights to the
   repository.
6. Check it from an installed copy: *Check for updates* in the window should offer it.

To try a setup without publishing it, run `.\package.ps1`, then run
`Releases\PcPowerCtl-X.Y.Z-setup.exe`. It installs over this PC's installation, like an update.
Inno Setup's standard switches work (`/SILENT`, `/VERYSILENT`, `/LOG=<file>`).

### Release notes

`publish.ps1` makes the notes the release body, and *Check for Updates* shows them as plain
text above *Install*. Write them for someone deciding whether to install now: what changed
for them, and what they need to do about it (usually nothing).

State plainly when a change affects when or how profiles are applied (the power-source logic,
how commands are run, their environment or timeouts): users' scripts depend on it.

## Pre-release validation checklist

- [ ] Full test suite passing, UI tests included (`dotnet test src/PcPowerCtl.sln -c Release`).
- [ ] Strict build clean: `dotnet build src/PcPowerCtl.sln -c Release -p:PcPowerCtlStrictBuild=true`.
- [ ] `<Version>` in `PcPowerCtl.csproj` is the version being published.
- [ ] Release notes written at `docs/release-notes/vX.Y.Z.md`.
- [ ] **A run on a real laptop**, when the release changes the power-source logic: unplug and
      plug the charger (and a USB-C one, with a detection command) and check the notification
      and the switch.
- [ ] **A real UPS**, when the release changes the UPS listener: with UPS Tools running on this PC
      and the UPS chosen, the settings show it on the grid; pull the UPS's plug and check the switch
      to the UPS's profile and back. Also with the UPS connected to UPS Tools on another device,
      which takes the firewall rule.
- [ ] **The installed service**, when the release changes it or how commands run (the UI tests
      run the service in console mode, as the test's user, so they never cover the session
      runner): install the setup, then check that an unelevated command and an *Admin* command
      both run (`whoami` in the log shows you for the first, `nt authority\system` for the
      second), that an *Admin* command naming a file of yours is refused, that the startup
      profile runs at sign-in, and that a charger change switches the profile.

## Installing for the first time

Download `PcPowerCtl-X.Y.Z-setup.exe` from the release and run it. The setup isn't signed, so
SmartScreen may ask first: *More info*, then *Run anyway*.

The folder is `C:\Program Files\PcPowerCtl` and stays that way, so the Start with Windows
registration and the Start menu shortcut keep working across updates. The settings, the
scripts and the service's log are in `%ProgramData%\PcPowerCtl` (which the service creates and
protects at its first start), and the tray app's log in `%LOCALAPPDATA%\PcPowerCtl`, both
separate from the installation, so neither an update nor an uninstall touches them. Uninstall
from Settings > Apps > Installed apps.

A 1.x installation (per user, in `%LOCALAPPDATA%\Programs\PcPowerCtl`) is a different
installation to Windows: uninstall it before installing 2.x. Nothing is carried over.
