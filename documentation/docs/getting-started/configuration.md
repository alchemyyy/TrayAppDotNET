# Configuration

In theory, any app settings you may need are properly exposed in the app's own settings UI (see [Settings Window](../shared/settings-window.md)). If this is not enough, the ***vast*** majority of parameters/constants for any given app are stored to and read from that app's own `settings.xml` file.

## The Data Folder

Each app keeps its settings, logs and other data in its own folder:

```text
%LocalAppData%\TrayAppDotNET\<App>
```

e.g. `%LocalAppData%\TrayAppDotNET\VolumeTrayAppDotNET`. It's the same folder whether the app is installed or portable. The quickest way there is **Settings** > **About** > **Files** > **Open** (the card is called **Open settings folder**).

What you'll find in it:

| File | What it is |
| --- | --- |
| `settings.xml` | Every setting the app saves. |
| `active.log` | The current log. |
| `old.log` | The previous log. The log rolls over once `active.log` reaches 10 MB or is 7 days old. |

Some apps keep a few more files next to those:

| App | Files |
| --- | --- |
| Battery | `learned-battery-usage.txt`, and `reports\battery-report.html` once you've generated a battery report. |
| Brightness | `profiles.xml` (your profiles), `displays.json` (displays it has seen), and a `nightlight` folder used by the Night Light integration. |
| Volume | `devices.xml` (per-device state). |

Two things in `%LocalAppData%\TrayAppDotNET` itself are shared by all apps: `versions.xml`, the cached release info for [Updates](updates.md), and `apps`, the install folder of Local installs. Fan Control also keeps `fan-control-active.marker` there while it controls fans; it records machine state (fans left under software control by a crash in this boot), so it stays there even with `--settings-dir`.

## Editing settings.xml

Each app reads `settings.xml` once at startup and writes it back when settings change. It doesn't watch the file. So:

1. Exit the app (**Exit** in its tray menu).
2. Edit `settings.xml`.
3. Start the app again.

If you edit the file while the app is running, your change is ignored until the next start, and the app overwrites it the next time it saves.

Every write goes to a temporary file first and then replaces `settings.xml`, so a crash or power loss mid-save leaves either the old file or the new one, never a half-written one. The same applies to the other data files listed above.

When the app can't use a file at startup:

- **Missing**: it starts with default settings and creates the file.
- **Not valid XML anymore**: it renames the file to `settings.xml.corrupt-<UTC date and time>` next to it, logs that, and starts with default settings. Your broken file is never overwritten, so you can fix it and rename it back while the app is closed.
- **Locked by another program** (after a few retries): it starts with default settings and saves nothing for the rest of that session, so the locked file stays as it was.

`profiles.xml`, `devices.xml`, `displays.json` and `learned-battery-usage.txt` follow the same rules. A setting with a value this version doesn't know (for example one written by a newer version) keeps its default; a hotkey whose action this version doesn't know is dropped.

## Autosave

`settings.xml` has an `Autosave` setting in every app. When it is on (the default), changes are written shortly after they happen and once more when the app exits. When it is off, only changes you make in the settings window are written; changes made elsewhere, such as the flyout's undocked position or Task Manager's column widths and layout, are not saved, and nothing is written at exit. Only Task Manager shows it as a toggle (**Settings** > **General** > **Autosave settings**).

Brightness and Fan Control used the `Autosave` element for something else before: in Brightness it's the **Autosave** toggle for brightness profiles, in Fan Control whether switching fan profiles also captures the live fan control state. Those keep their `Autosave` element; the app-wide switch is stored as `AutosaveSettings` in these two apps.

## Resetting to Defaults

There's no button that resets everything (theme colors have their own **Reset**, see [Themes](../shared/themes.md)). To start fresh, exit the app, delete or rename `settings.xml`, and start it again. Deleting the whole data folder resets the app-specific files listed above too.

***A fresh `settings.xml` turns Run on startup back on***, since it's on by default and gets applied when the app runs without a settings file. Turn it off again afterwards if you don't want it.

## Portable vs Installed

To these apps, there is not much difference between running portable and being installed:

- Both use the same data folder, so a portable copy and an installed copy of the same app share their settings.
- Both update themselves in place, see [Updates](updates.md).
- Only installed copies get an entry in Windows Settings > Apps, Start Menu entries, the optional desktop shortcut, and show up in the installer.
- [Run on startup](#run-on-startup) prefers an installed copy over the one you're running.
- By default only one copy of an app runs at a time, no matter where it's installed. See [One Copy at a Time](#one-copy-at-a-time).

Installing a portable copy is covered in [Installation](installation.md#installing-from-a-portable-copy).

## Run on Startup

**Settings** > **General** > **Run on startup** starts the app when you sign in. It's on by default: the first time an app runs without a `settings.xml`, it turns this on by itself.

It works with a plain shortcut, `<App>.lnk`, in your Startup folder (type `shell:startup` into the Run dialog to open it). The shortcut passes `--autostart`, which is how an app knows it was started at sign-in. The toggle just mirrors whether that shortcut exists, so deleting the shortcut by hand turns the setting off too. The card shows where the shortcut currently points.

The shortcut always points at the best copy it can find, in this order:

1. The System install (`C:\Program Files\TrayAppDotNET\<App>.exe`).
2. The Local install (`%LocalAppData%\TrayAppDotNET\apps\<App>.exe`).
3. The exe you're running, i.e. a portable copy.

So turning it on from a portable copy still points it at an installed copy if you have one. Installing or uninstalling a copy moves the shortcut along. If the shortcut ends up pointing at an exe that's gone, an installed copy repoints it at itself on its next start.

The Startup folder and the data folder are both per Windows user. With a System install, each user gets their own shortcut the first time they run the app, and turning it off for one user doesn't affect anyone else.

Task Manager has a **Start minimized** option under this setting. It only applies to sign-in launches; starting the app yourself always opens the window. See [Task Manager](../apps/task-manager/index.md).

## Using a Different Data Folder

Launching an app with `--settings-dir <path>` makes it use `<path>` instead of `%LocalAppData%\TrayAppDotNET\<App>` for `settings.xml`, the logs and its other data files. Handy for keeping a second set of settings around, or keeping a portable copy's settings next to it.

```text
VolumeTrayAppDotNET.exe --settings-dir "D:\Portable\VolumeSettings"
VolumeTrayAppDotNET.exe --settings-dir %USERPROFILE%\tadn\volume
```

How it behaves:

- Relative paths resolve against the folder you launch from, and environment variables like `%USERPROFILE%` get expanded.
- The folder is created if it doesn't exist yet.
- A path that ends in a backslash must not be quoted. `"C:\dir\"` swallows the closing quote under Windows' quoting rules, and the app refuses to start. Write `"C:\dir"` or `C:\dir\` instead.
- If the path is missing or unusable, the app shows an error and exits.
- The override sticks across crash recovery restarts, the restart after changing the rendering backend, and the restart after an update.
- Turning on Run on startup from an instance with an override writes the override into the startup shortcut. A brand-new override folder doesn't turn Run on startup on by itself.
- `versions.xml` and the install folder are unaffected. Only the per-app folder moves.
- Uninstalling from Windows Settings with **Delete my settings** removes only the default folder, never the override.

The full list of arguments is in [Launch Arguments](launch-arguments.md).

## One Copy at a Time

By default each app runs once per Windows session. Starting it again replaces the running copy, even with a different `--settings-dir`. A plain start of Task Manager (no arguments) brings the running window forward instead. The two processes you normally see are the app and its [crash watcher](../shared/crash-recovery.md).

For debugging, start a separate copy without replacing or activating the regular one:

```text
VolumeTrayAppDotNET.exe --debug-instance --settings-dir "%TEMP%\VolumeDebug"
```

The debug copy gets its own tray icon and doesn't answer launches meant for the regular copy. The crash watcher and restarts from Settings keep `--debug-instance`; the Run on startup shortcut doesn't. As with `--settings-dir`, this launch doesn't use the scheduled task to run as administrator.

Without `--settings-dir` both copies use the same files. Even with separate folders, global hotkeys and hardware are shared. Don't let two copies control the same fans or displays.
