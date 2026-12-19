# hush 🤫

Stops a list of background apps and turns off their autostart with one click; the next click turns
autostart back on and starts the apps, for the apps whose autostart setting is on.

```
hush                   open the hush prompt; holding SHIFT while starting hush always opens it
hush toggle            what the desktop shortcut runs; see "The desktop shortcut"
hush off | on          explicit; safe to run twice. off again stops listed apps that are running
hush status | list
hush add <path|processname|pid|servicename>    apps off: it is turned off and stopped at once
hush autostart <id|name|pattern> on|off|record|add
hush remove <id|name|pattern>                  if apps are off, the app gets its autostart back and restarts
hush stop <id|name|pattern> close|kill|auto
hush timeout [300ms|5s|1m|2h]
hush install           copy to %LOCALAPPDATA%\Programs\hush, add to PATH, create "Hush toggle" on the desktop
hush uninstall         turn apps back on, remove shortcut, PATH entry, list and exe
```

Commands work with or without dashes: `hush off` = `hush --off`.

Patterns: `*` = anything, `?` = one character, matched against id and name (`*` = all apps, `*one*`).
More than one match asks for confirmation; `-y` / `--yes` skips it. In bash, quote the pattern: `'*'`.

The list lives in `%APPDATA%\hush\apps.json` (Linux: `~/.config/hush/apps.json`).

## How autostart is turned off

Windows: the same switch Task Manager's Startup tab uses (`Explorer\StartupApproved`), plus Store app
startup tasks. hush saves each value first and writes it back on `hush on`, so entries you turned off
yourself stay off. Machine-wide (HKLM) entries need admin; without it hush warns and skips them.
Linux: `Hidden=true` in `~/.config/autostart/*.desktop`.

## Autostart setting

Every app on the list has an autostart setting (`hush list`, column AUTOSTART). `hush add` sets it from the app's
autostart at that moment. On `hush on`:

- `on`: its autostart values go back as they were (all on, if none was on) and hush starts it.
- `off`: its autostart stays off and it is not started.

`hush autostart <id> on|off` changes it. With apps on, it applies at once: `on` turns the autostart on and starts
the app, `off` turns the autostart off (the app keeps running). With apps off, it applies at the next `hush on`.
Lists from before this setting get it from the autostart values saved at the last `hush off`.

- `record`: look again how the app starts at login and keep its exact command (switches and all). Use it after
  turning on the app's own "start with Windows" setting, when `hush add` found nothing because it was off then.
- `add`: for an app without any autostart, hush writes one: a Run value (`"<path>"`, or
  `explorer.exe shell:AppsFolder\<app id>` for Store apps; Linux: `~/.config/autostart/<name>.desktop`), then as `on`.
  `hush remove` leaves that value in place.

## Services (Windows)

`hush add` recognises a service that runs in its own process (by exe, process name, pid or service name; not
services inside a shared `svchost`). Its start type is its autostart: `auto` and `delayed` = on, `manual` = off.
A disabled service is refused, and a listed service that someone sets to disabled leaves the list silently.

Off sets the service to manual (never disabled) and stops it; on puts the start type back and starts it, all through
`sc.exe`. Those steps need admin: hush collects them and runs them together behind one admin prompt per command,
only when there is something to change. Cancelling the prompt leaves the services as they were; the next `hush off`
tries again. Other software can start a manual service while apps are off; a second `hush off` stops it again.

## How apps are stopped

On Windows every app is asked to close through the Restart Manager (the sign-out messages installers use),
one session per app, all in parallel, with one shared wait (`timeout`, default 5s). Whatever is left is
killed. Linux: kill only.

Per app, `stop <id> close|kill|auto` picks the method. `auto` (default) asks once and remembers whether it
worked; `hush list` shows `auto:close`, `auto:kill` or `auto:?` (not tried yet). Setting `auto` again makes it
re-learn, e.g. after raising the timeout.

## How apps are restarted without popping up

Some apps (WhatsApp, Phone Link) open their window when restarted. After a relaunch hush waits up to 15 s
for the app's window and learns what to do with it (`hush list`, column START):

- `hidden`: no window appears; nothing to do.
- `tray`: a normal close request hides it to the tray; hush sends that.
- `minimize`: a close request quits the app; hush starts it once more and minimizes it without taking focus.

The window can be visible for a moment before it disappears.

## The desktop shortcut

Windows only. The icon shows the current state: gray = apps off, colored = apps on. Every `hush on`/`hush off`
updates it, however it was started.

When the apps are off, a click asks first: "This will turn on all N apps on the hush list with autostart on. Continue?"
It goes on by itself after 5 s unless you press Cancel or ESC. In a terminal: N or ESC stops it,
Y or Enter goes on at once. `hush on` and `hush toggle -y` never ask.

## Build

```
dotnet test
dotnet publish src/hush -c Release -r win-x64 -o artifacts/win-x64     # ~11.6 MB trimmed single file
dotnet publish src/hush -c Release -r linux-x64 -o artifacts/linux-x64
artifacts\win-x64\hush.exe install
```

NativeAOT: install the Visual Studio "Desktop development with C++" workload, then add `-p:PublishAot=true`.

The console window stays hidden on a shortcut start because of `consoleAllocationPolicy=detached` in
`app.manifest` (Windows 11 24H2+).

Icon: Microsoft Fluent Emoji, MIT, see `THIRD-PARTY-NOTICES.md`.

## License

MIT, see `LICENSE`. The icon is Microsoft Fluent Emoji (MIT), see `THIRD-PARTY-NOTICES.md`.
