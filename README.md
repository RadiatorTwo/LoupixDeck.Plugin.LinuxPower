# LoupixDeck.Plugin.LinuxPower

Power controls for a Linux desktop. Linux only; the plugin does not load on Windows or macOS.

The plugin talks to the system services over their own D-Bus APIs. It runs no command-line
tools and needs no udev rules or root rights in the active local session.

## Commands

| Command | Service |
|---|---|
| Suspend, Reboot, Power off | systemd-logind (`org.freedesktop.login1`); polkit may ask for a password |
| Power saver, Balanced, Performance | power-profiles-daemon or tuned-ppd |
| Power profile (display) | power-profiles-daemon or tuned-ppd |
| Keep awake (toggle, shows On/Off) | logind idle inhibitor, plus the XDG portal or `org.freedesktop.ScreenSaver` |
| Battery (display) | UPower display device; empty without a battery |
| Display brightness (dial, 5 % per tick, press resets to 50 %) | reads `/sys/class/backlight`, writes through logind |

Keep awake blocks idle: no screen blanking, no lock, no automatic suspend. A suspend from the
Suspend button still works while it is on.

A profile the hardware does not offer is refused with a warning in the log that lists the
offered profiles. Many machines and every virtual machine offer only `power-saver` and
`balanced`. A failed action logs the D-Bus error, for example a missing service.

## Build

```bash
dotnet build -c Release
```

## Try it locally

```bash
loupix install          # packs the plugin and copies it into the LoupixDeck plugins folder
```

Restart LoupixDeck afterwards. `loupix install --debug` targets the plugins folder of a Debug build.

## Release

`loupix pack` writes the Plugin Store files to `dist/`. For a store release, bump `version` in
`plugin.json`, then publish a GitHub release tagged `v<version>`; the workflow in
`.github/workflows/release.yml` builds and attaches the files.
