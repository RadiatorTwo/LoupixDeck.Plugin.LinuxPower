# LoupixDeck.Plugin.LinuxPower

Power controls for a Linux desktop. Linux only; the plugin does not load on Windows or macOS.

Based on the Linux power plugin from RadiatorTwo/LoupixDeck#745 by @ascendedent, used with permission.

## Commands

| Command | Tool |
|---|---|
| Suspend, Reboot, Power off | `systemctl` |
| Power saver, Balanced, Performance, Power profile (display) | `powerprofilesctl` |
| Keep awake (toggle, shows On/Off) | `systemd-inhibit` |
| Battery (display) | `/sys/class/power_supply`, system-scope battery only |
| Display brightness (dial, 5 % per tick, press resets to 50 %) | `brightnessctl`, else writes `/sys/class/backlight` |

A missing tool leaves the command without effect and logs a warning. Writing the backlight
directly needs a udev rule that gives the user write access; `brightnessctl` ships one.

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
