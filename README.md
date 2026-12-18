# hush 🤫

Stops a list of background apps and turns off their autostart with one click; the next click turns
autostart back on and restarts the apps it stopped.

```
hush                     open the hush prompt; holding SHIFT while starting hush always opens it
hush --off | --on        explicit; safe to run twice
hush --status | --list
hush --add <path|processname|pid>
hush --remove <id|name|pattern>   if apps are off, the app gets its autostart back and restarts
hush --stop <id|name|pattern> close|kill|auto
hush --timeout [300ms|5s|1m|2h]
hush --install           copy to %LOCALAPPDATA%\Programs\hush, add to PATH, create "Hush toggle" (hush --toggle) on the desktop
hush --uninstall         turn apps back on, remove shortcut, PATH entry, list and exe
```

Patterns: `*` = anything, `?` = one character, matched against id and name (`*` = all apps, `*one*`).
More than one match asks for confirmation; `-y` / `--yes` skips it. In bash, quote the pattern: `'*'`.

The list lives in `%APPDATA%\hush\apps.json` (Linux: `~/.config/hush/apps.json`).

## How autostart is turned off

Windows: the same switch Task Manager's Startup tab uses (`Explorer\StartupApproved`), plus Store app
startup tasks. hush saves each value first and writes it back on `--on`, so entries you turned off
yourself stay off. Machine-wide (HKLM) entries need admin; without it hush warns and skips them.
Linux: `Hidden=true` in `~/.config/autostart/*.desktop`.

## How apps are stopped

On Windows every app is asked to close through the Restart Manager (the sign-out messages installers use),
one session per app, all in parallel, with one shared wait (`--timeout`, default 5s). Whatever is left is
killed. Linux: kill only.

Per app, `--stop <id> close|kill|auto` picks the method. `auto` (default) asks once and remembers whether it
worked; `--list` shows `auto:close`, `auto:kill` or `auto:?` (not tried yet). Setting `auto` again makes it
re-learn, e.g. after raising the timeout.

## How apps are restarted without popping up

Some apps (WhatsApp, Phone Link) open their window when restarted. After a relaunch hush waits up to 15 s
for the app's window and learns what to do with it (`--list`, column START):

- `hidden`: no window appears; nothing to do.
- `tray`: a normal close request hides it to the tray; hush sends that.
- `minimize`: a close request quits the app; hush starts it once more and minimizes it without taking focus.

The window can be visible for a moment before it disappears. The "Apps enabled" message shows meanwhile.

## Build

```
dotnet test
dotnet publish src/hush -c Release -r win-x64 -o artifacts/win-x64     # ~11.6 MB trimmed single file
dotnet publish src/hush -c Release -r linux-x64 -o artifacts/linux-x64
artifacts\win-x64\hush.exe --install
```

NativeAOT: install the Visual Studio "Desktop development with C++" workload, then add `-p:PublishAot=true`.

The console window stays hidden on a shortcut start because of `consoleAllocationPolicy=detached` in
`app.manifest` (Windows 11 24H2+).

Icon: Microsoft Fluent Emoji, MIT, see `THIRD-PARTY-NOTICES.md`.
