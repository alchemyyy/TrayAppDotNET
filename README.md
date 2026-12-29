<h1 align="center"><span>TrayAppDotNET</span>&nbsp;<sup><img src="./documentation/readme_images/tadnlogo.png" alt="TrayAppDotNET logo" width="48" align="middle"></sup></h1>
<p align="center"><em>A suite of Windows 11 apps focused around one of the most under-loved pieces of UX ever.</em></p>

<p align="center">
  <a href="https://github.com/alchemyyy/TrayAppDotNET/blob/main/LICENSE">
    <img src="https://img.shields.io/github/license/alchemyyy/TrayAppDotNET?style=for-the-badge" alt="License">
  </a>
  <a href="https://github.com/alchemyyy/TrayAppDotNET/releases/latest">
    <img
      src="https://img.shields.io/badge/dynamic/regex?url=https%3A%2F%2Fapi.github.com%2Frepos%2Falchemyyy%2FTrayAppDotNET%2Freleases%2Flatest&amp;search=%22tag_name%22%3A%5Cs%2A%22TrayAppDotNET_%28%5B%5E%22%5D%2B%29%22&amp;replace=%241&amp;label=release&amp;style=for-the-badge"
      alt="Latest release">
  </a>
  <a href="https://github.com/alchemyyy/TrayAppDotNET/stargazers">
    <img src="https://img.shields.io/github/stars/alchemyyy/TrayAppDotNET?style=for-the-badge&amp;logo=github" alt="GitHub stars">
  </a>
  <a href="https://discord.gg/nzg7jm8yKC">
    <img src="https://img.shields.io/discord/1501706636535009390?style=for-the-badge&amp;logo=discord&amp;logoColor=white&amp;label=Discord&amp;cacheSeconds=300" alt="Discord members">
  </a>
  <a href="https://trayapp.net">
    <img src="https://img.shields.io/badge/Website-trayapp.net-0078D4?style=for-the-badge&amp;logo=windows11&amp;logoColor=white" alt="Website">
  </a>
</p>

## Overview

<p align="center">These are my projects for replacing, and adding to, the Windows 11 tray system apps. For the best effect, I recommend removing the stock Windows tray icons with <a href="https://windhawk.net/">Windhawk</a>.</p>

<figure align="center">
  <table>
    <tr>
      <td width="50%" align="center" valign="top">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./documentation/readme_images/title_stock_dark.svg">
          <img src="./documentation/readme_images/title_stock_light.svg" alt="Stock Windows 11">
        </picture>
        <br>
        <img src="./documentation/readme_images/tray_stock.png" alt="Stock Windows 11 tray" width="100%">
      </td>
      <td width="50%" align="center" valign="top">
        <picture>
          <source media="(prefers-color-scheme: dark)" srcset="./documentation/readme_images/title_tadn_dark.svg">
          <img src="./documentation/readme_images/title_tadn_light.svg" alt="TrayAppDotNET">
        </picture>
        <br>
        <img src="./documentation/readme_images/tray_tadn.png" alt="TrayAppDotNET tray" width="100%">
      </td>
    </tr>
  </table>
  <figcaption><div align="center"><em>This is an incomplete example. Stock tray icons were removed with <a href="https://windhawk.net/mods/taskbar-tray-system-icon-tweaks">this Windhawk mod</a>.</em></div></figcaption>
</figure>

<br>

**Project status**: These apps should all be considered to be in alpha. They're exceptionally stable, but there are still large gaps in some apps that need to be completed.


## Installation

[Downloads Page](https://github.com/alchemyyy/TrayAppDotNET/releases) | Grab the latest installer for whichever app(s) you'd like, or download the bundled suite. Then install it. Done.

<div>Notes:</div>

* `Installer_{AppName}_{version}.exe` is a single-app installer. 
* `Installer_TrayAppDotNET_{version}.exe` is the app bundle, with a GUI selector for which apps to install. 

These apps can all run portably. To these apps, there is not much difference between running portable vs being installed. All app settings and logs are saved to `%LocalAppData%\TrayAppDotNET` by default.

### Configuration

In theory, any app settings you may need are properly exposed in the app's own settings UI. If this is not enough, the ***vast*** majority of parameters/constants for any given app are stored to and read from that app's own `settings.xml` file.

In the future, apps will also generate a file for UI constants. **Every. single. UI constant.** is defined in AXAML.

## Gallery

<table>
<tr>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_batadn.ico" alt="Preview" width="32" align="middle"></sup> <span>BatteryTrayAppDotNET</span>&nbsp;</h3>

</td>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_btadn.ico" alt="Preview" width="32" align="middle"></sup> <span>BrightnessTrayAppDotNET</span>&nbsp;</h3>

Control the *actual* brightness of external displays, as well as Windows brightness (laptops) and Windows Night Light.

I kept running into DDC failures with [Twinkle Tray](https://github.com/xanderfrangos/twinkle-tray), and I don't like Electron. I took inspiration from the fluent layout it used, so many thanks to Xander Franfangos for that! This was the first "major" TADN app I made. There are quite a few features.

<p align="center">
  <img src="./documentation/readme_images/ui_btadn.png" alt="Preview" width="100%" align="center">
</p>

<details>
<summary><strong>Features</strong></summary>
  
* User profiles
* Windows Night Light integration
* Brightness synchronization
* Control disengagement
* Day/Night curve
	* Auto re-engage
	* Quick-swap
	* Disengage timer
	* Graphical curve editor
    * Obliquity compensation
* Robust DDC recovery and fast apply
* Windows brightness support
* Display management
	* Renaming
	* Brightness normalization
	* DDC tuning
* Mouse wheel tray icon
	* Works with touchpad
	* No global mouse hook
* Hold-to-adjust hotkey
	* Hold Win+Alt+C and scroll or use the arrow keys
	* The flyout marks the selected slider, or stays hidden
* Dynamic tray icon
	* Solar eclipse visual shows current brightness level
</details>

</td>
</tr>
<tr>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_fctadn.ico" alt="Preview" width="32" align="middle"></sup> <span>FanControlTrayAppDotNET</span>&nbsp;</h3>

Not to be confused with the very popular "Fan Control" project. I find that app cumbersome, and I find it odd its not open source. Like Fan Control, this project is essentially a UX wrapper around LibreHardwareMonitor, and nothing more.

<p align="center">
  <img src="./documentation/readme_images/flyout_fctadn.png" alt="Preview" width="80%" align="center">
</p>

</td>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_ntadn.ico" alt="Preview" width="32" align="middle"></sup> <span>NetworkTrayAppDotNET</span>&nbsp;</h3>

As simple as it gets. The still-embedded Win10 Windows Network flyout works great, so this little app just invokes it. Still comes with some quick-access features via its tray context menu.

<p align="center">
  <img src="./documentation/readme_images/flyout_ntadn.png" alt="Preview" width="80%" align="center">
</p>

</td>
</tr>
<tr>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_tmtadn.ico" alt="Preview" width="32" align="middle"></sup> <span>TaskManagerTrayAppDotNET</span>&nbsp;</h3>

A "reimplementation" of the Windows 11 Task Manager.

The official Task Manager has become far too stuttery for me. While "fixing that", some extra bells and whistles were added.

<p align="center">
  <img src="./documentation/readme_images/flyout_tmtadn.png" alt="Preview" width="100%" align="center">
</p>

<details>
<summary><strong>Features</strong></summary>
  
* Combined process + details view
	* Zoom + stretch
	* Dynamic sum totals
	* Multi-select
	* View options
	* Searchable columns
	* Column customization
* Enhanced search
	* Search saving
* Enhanced performance view
	* Preview graphs
	* Draggable device list
	* Live cursor graph hover
	* Physical memory layout
	* Single core metrics
* Background mode
* Modern tray icon with display modes
</details>

</td>
<td width="50%" valign="top">

<h3><sup><img src="./documentation/readme_images/app_vtadn.ico" alt="Preview" width="32" align="middle"> </sup> <span>VolumeTrayAppDotNET</span>&nbsp;</h3>

A volume mixer and audio endpoint manager.

EarTrumpet users will find this familiar. I took inspiration from it in this design. Originally, I'd modified EarTrumpet to sort its mixer bottom-up like this, to minimize mouse movement distance. Since that project seems to have been abandoned, I took a crack at the whole thing.

<p align="center">
  <img src="./documentation/readme_images/flyout_vtadn.png" alt="Preview" width="80%" align="center">
</p>

<details>
<summary><strong>Features</strong></summary>

* Configurable flyout structure
* Recording device support
* Bluetooth management
* Device management
	* Renaming
	* Defaulting
	* Visibility
* Smooth peak meters
	* The visual indicator of the current volume level
* Touchpad scroll tray icon
	* No global mouse hook
* Hold-to-adjust hotkey
	* Hold Win+Alt+V and scroll or use the arrow keys
	* Left/Right picks the device
</details>

</td>
</tr>
</table>

All apps come with the following features:

* Flyout undocking (where applicable)
* Searchable settings (with fuzzing)
* Live theme customization
* Rebindable global hotkeys (Task Manager instead has fixed table and window shortcuts plus an optional Ctrl+Shift+Esc takeover)
* Update system
* Crash recovery
* Customizable tray menus (where applicable)

User documentation for every app and the shared features is in [`documentation/docs`](./documentation/docs/index.md).

## Development

Project management is built around Visual Studio 2026. Here are the necessary tools to compile it yourself.

* .NET 11 SDK
* Visual Studio Build Tools 17 with:
  * Desktop C++ environment
  * MSVC v143
  * Windows 11 SDK 10

This mono-repo is set up such that every app also has its own slnx file, so its possible to open only one thing at a time in Visual Studio. Fan Control vendors LibreHardwareMonitor and its other dependencies as git submodules, so clone with `--recurse-submodules` (or run `git submodule update --init --recursive`).

```powershell
# Everything, Debug (apps, Common, generators, installer factory, tests)
dotnet build TrayAppDotNET.slnx -c Debug -p:Platform=x64
dotnet test TrayAppDotNET.slnx -c Debug -p:Platform=x64 --no-build

# One app, Release: publishes Native AOT and stamps Installer_<App>_<build>.exe beside it
dotnet build VolumeTrayAppDotNET\src\VolumeTrayAppDotNET.csproj -c Release -p:Platform=x64
# Add -p:TrayAppDotNETStampAppInstaller=false to skip the installer stamping while iterating
```

To debug alongside a running copy, select the **DebugInstance** launch profile in Visual Studio or run `dotnet run --project VolumeTrayAppDotNET\src --launch-profile DebugInstance`. Each app's profile runs without a watcher and keeps settings and logs in `%LOCALAPPDATA%\TrayAppDotNET\Debug\<App>`. The default profile still uses the normal single-instance rule.

The installer elevated-worker tests in `TrayAppDotNETInstaller.Tests` and Task Manager's opt-in kill-helper smoke test touch elevation; see `.agents/PROJECT_MAP.md` for the test projects, build files and CI workflows (`.github/workflows/tests.yml` runs every test project on pushes and pull requests).

## Misc Details

<details>
<summary><h3>Launch arguments</h3></summary>

| Argument | Intended use | Behavior |
| --- | --- | --- |
| No arguments | User | Start the app normally under the crash watcher. |
| `--autostart` | Startup shortcut | Mark a sign-in launch. The Run on startup shortcut passes it, the watcher forwards it to every monitored process it starts, and apps with a Start minimized option only honor that option when it is present. |
| `--hidden` | Installer | Start in the notification area without showing a window, whatever the startup settings say. The installer passes it to the apps it launches when it finishes, and the watcher forwards it to every monitored process it starts. Only Task Manager opens a window at startup, so it is the only app this changes. |
| `--debug-instance` | Debugging | Start a separate copy with its own tray icon without replacing or activating the regular instance. The flag alone does not separate settings or logs. Use `--settings-dir` for that. Global hotkeys and hardware are still shared. |
| `--settings-dir <path>` | User/script | Use `<path>` instead of `%LOCALAPPDATA%\TrayAppDotNET\<App>` for settings.xml, logs and the app's other data files. Relative paths resolve against the working directory and environment variables such as `%USERPROFILE%` expand. The folder is created on first use. If the value after the flag is missing or is not a usable folder path, the app exits with code 2; a path that ends in a backslash must not be quoted. The watcher, the rendering restart, Restart from installed, the update restart and Brightness's Night Light and DDC helpers keep the override. Task Manager's elevated helpers don't receive it and write no files; the broker's log lines go to the app's own log. Turning on Run on startup from an instance with an override writes it into the startup shortcut, and a new override folder does not turn Run on startup on by itself. The single-instance rule is unchanged, so starting a second copy with a different folder still replaces the running one: it asks the running copy to exit through its normal exit path and ends it by force only after five seconds. The Windows uninstall entry passes no override, so removing settings there deletes only the default folder. |
| `--installer` or `--install-gui` | User | Open the one-page installer. Local installation is selected by default. Selecting system installation causes Windows to display a UAC prompt after Install is clicked. The window writes no settings and creates no startup shortcut. |
| `--install-headless <scope>` | User/script | Install without opening a window, print progress lines (`[NN%] stage`) and the result to the parent console or redirected standard output, then exit without starting the installed copy. `<scope>` is `local` or `system`. System scope causes Windows to display a UAC prompt. |
| `--install <scope>` | User/script | Compatibility alias for `--install-headless <scope>`. |
| `--installlocal` | User/script | Install locally without opening a window, then start the installed instance (through the desktop shell with `--hidden` when the caller is elevated). |
| `--installsystem` | User/script | Install system-wide without opening a window, display the Windows UAC prompt, then start the installed instance (through the desktop shell with `--hidden` when the caller is elevated). |
| `--desktop-shortcut <true|false>` | User/script | Create or remove the desktop shortcut during a headless install. Omitted, an existing shortcut is left as it is. |
| `--start-menu-shortcut <true|false>` | User/script | Keep or remove the Start Menu entry during a headless install. Omitted, a fresh install gets one and a reinstall leaves the entries as they are. |
| `--run-as-administrator <true|false>` | Installer/script | Task Manager only, system scope only: turn Always run as administrator on or off for the installing account during a headless install. Omitted, the setting is left as it is. The installers send `true` by default for a Task Manager system install, with a warning and a check box to leave it off. Fan Control's system install always turns it on and has no choice. |
| `--uninstall <installDir> --scope <scope>` | App/Windows uninstall entry | Open the uninstaller for the supplied installation. Confirming a system uninstall causes Windows to display a UAC prompt; declining it keeps the window open with the reason. The window writes no settings. |
| `--uninstall-gui <installDir> --scope <scope>` | App/Windows uninstall entry | Alias for `--uninstall`. |
| `--uninstall-headless <scope>` | User/script | Uninstall without opening a window, printing progress lines (`[NN%] stage`) to the parent console or redirected standard output. `<scope>` is `local` (or `user`, `localappdata`) or `system` (or `programfiles`); store scopes are rejected. System scope causes Windows to display a UAC prompt. |
| `--delete-settings <true|false>` | User/script | Choose whether `--uninstall-headless` also removes the application's settings. The default is `false`. |
| `--scope <scope>` | App helper | Select an installation for uninstall operations. Accepted values are `user`, `local`, `localappdata`, `system`, `programfiles`, `store`, and `windowsstore`. |
| `--watcher` | App helper | Run the crash watcher process. It restarts the app after a crash, stops when the app exits with code 0 or 1, and after exit code 3 while it sees Windows ending the session restarts it only once the session turns out to continue. Exit code 3 at any other time counts as a crash. Every restart counts toward the repeated-crash limit. |
| `--monitored --watcher-pid <pid>` | App helper | Run the monitored app process owned by the watcher with the supplied watcher PID. |
| `--watcher-pid <pid>` | App helper | Supplies the watcher PID to a monitored app instance. |
| `--install-system --source <sourceExe> --build <buildNumber>` | App helper | Continue a system installation after Windows has displayed the UAC prompt, then write system uninstall and shortcut metadata. |
| `--sync-start-menu [--remove-scope <scope>]` | App helper | Reconcile the Start Menu shortcuts of every profile. Refused (exit code 1) when not elevated. |
| `--uninstall-prepare --scope <scope> [--delete-settings <true|false>] [--settings-dir <path>]` | App helper | The uninstall, run by the installed exe of the scope (through the Windows UAC prompt for system scope): remove shell integration, stop the installed process, remove the app's files, optionally delete settings, and delete its own exe through a detached System32 `cmd.exe` once it has exited. |
| `--progress-pipe <name>` | App helper | Named pipe through which an elevated install or uninstall helper reports its progress stages to the process that started it. |
| `--remove-scope <scope>` | App helper | Scope value consumed by `--sync-start-menu` when removing shortcuts for an uninstalling scope. |
| `--update-apply` | App helper | Run by the installed exe itself: copy the downloaded package into a staging folder inside the install folder, verify its SHA-256, and replace the app's payload files as a journaled transaction after the running app exits. Windows displays a UAC prompt only when the installation directory requires elevation. |
| `--update-restart` | App helper | Restart the installed app after update commit or rollback, then clean the staging directory. This process is deliberately not elevated. |

</details>

### Architecture

* Apps: .NET 11, Avalonia 12, compiled to Native AOT.
* Installers: .NET Framework 4.8, WPF (`Installer_<App>_<version>.exe` and the suite installer; each app also has its own built-in install and uninstall windows)

### AI Usage

I make use of frontier LLM's *heavily* in this project. For what it's worth, I am actually a software engineer; I do actually read and review what gets written, as well as use my own fingers to write code myself sometimes - not just prompts. 

I am not about to spend 6 months slogging through a thousand Windows API's and ABI's just for one feature to barely work, or another 2 months refactoring the entire codebase for any number of reasons. However, the architecture and design choices are all done by me. I also keep stylesheets around to somewhat enforce my own standards and preferences upon LLMs.

I allow LLMs complete reign over spamming test code. I do not write test-driven code, and any broken tests will inevitably be cleaned by an LLM. The more "coverage", the merrier.

My AI code philosophy aligns closely with Nonary's if you want to read more. | [Link](https://github.com/Nonary/vibeshine#why-use-aigenerated-code-concerns-about-technical-debt)

### Versioning

These projects don't use semver. There is no API contract to uphold, and I would prefer not assigning bizzare meaning to semvers that would cause them to look like they're flying all over.

The TrayAppDotNET version increments every single release. If an app isn't scheduled to have a new release, or has no changes, the publish workflow will go grab the previous release artifact for that app and re-publish it. This is done so it is consistently simple to download build artifacts.

Note: The installer wrapper has no published version and simply aligns itself with the latest TrayAppDotNET release. Any re-published apps will be packaged into the latest installer release.

## Translation

All these apps are fully localized with resx, but not currently integrated with any translation providers (Weblate, etc.). 

Localization files live in `{APP}/src/Localization/Strings.{LANGUAGE}.resx`.

There is a localization file for each app, the installer, and one in the Common project for strings shared across all apps.

## License

[GNU General Public License v3.0](https://github.com/alchemyyy/TrayAppDotNET/blob/main/LICENSE)
