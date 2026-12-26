# RotateMac

**Windows has random MAC addresses for Wi-Fi. When do they change? Great question. Windows would rather
not say.**

Windows 10 generously lets you mark a Wi-Fi network to use a random MAC address. Is it a new one every
day? Every connection? Every full moon? The settings page has a switch, and apparently that's all the
information you deserve.

This would be a charming little mystery if public Wi-Fi weren't so fond of rationing people by MAC
address. Some places at least have the decency to kick you out when your time is up. The classier ones
keep you connected and quietly slow you to a crawl, so you can sit there admiring your full signal bars
and blaming your laptop.

Surely the network was just busy? I checked. My phone hopped over from 4G as a brand-new device and
joined the same access point on the same channel. It was very fast. What a coincidence.

So I wanted two things:

1. **To know when Windows actually changes the MAC.** It took reading the WLAN service's machine code,
   because putting it in the settings page would have been too easy.
   [The answer is below](#when-does-windows-change-the-mac). Spoiler: with plain "On", it doesn't.
   Your "random" address is the same one on that network, every single time.
2. **A button that changes it now.** Revolutionary, I know.

RotateMac is that button. It asks Windows to do the job through its own Wi-Fi API (`wlanapi.dll`)
instead of poking a `NetworkAddress` value into the registry and praying that your Wi-Fi card's vendor
feels like honoring it. One small exe, nothing to install, no registry writes.

## Requirements

- Windows 10 or 11 with .NET Framework 4.8 (included since Windows 10 version 1903)
- A Wi-Fi adapter and driver that support MAC randomization; RotateMac tells you if yours doesn't

Tested on Windows 10 22H2. Windows 11 is untested.

## Use

Download `RotateMac.exe` from the Releases page and run it. Changing the MAC drops the Wi-Fi
connection for a few seconds.

- **Rotate MAC** gives the current network a new random MAC.
- **Use original MAC** turns randomization off for that network and goes back to the hardware MAC.

With arguments it works as a command-line tool:

```
RotateMac status
RotateMac rotate   [--profile <name>] [--daily on|off] [--interface <guid>] [--dry-run] [--force]
RotateMac original [--profile <name>] [--interface <guid>] [--dry-run] [--force]
RotateMac /help
```

It is a windowed app, so shells don't wait for it. Use `.\RotateMac.exe status | Out-Host` in
PowerShell or `start /wait RotateMac.exe status` in cmd.

## When does Windows change the MAC?

Found by reading the Windows 10 WLAN service (`wlansvc.dll` 10.0.19041.3636). For a saved network the
MAC is derived again at every connection, not picked at random:

```
SHA256(per-adapter secret | profile randomizationSeed | SSID | hardware MAC [| UTC date])
```

The first 6 bytes become the MAC, marked as a locally administered unicast address. So:

- **On**: the same MAC for that network every time, until the seed changes.
- **Change daily**: a new MAC at the first connection after 00:00 UTC, never during a connection.

RotateMac saves a new `randomizationSeed` in the network's profile with `WlanSetProfile` and reconnects.
It reads the per-adapter secret only to predict the MAC and check the result.

## Limits

- 802.1X (enterprise) networks need confirmation, because overwriting the profile may drop saved
  sign-in details. Group Policy networks are read-only.
- The support status comes from an undocumented `wlanapi.dll` call and shows "unknown" if Windows
  stops offering it.
- Follow the rules of the networks you connect to.

## Build

With the .NET SDK on Windows:

```
dotnet build -c Release
```

`RotateMac.exe` appears next to the project file.

## Release

Push a version tag. GitHub Actions builds the exe, sets its version from the tag, and publishes it with
a SHA-256 file:

```
git tag v2.0.0
git push origin v2.0.0
```

## License

[MIT](LICENSE)
