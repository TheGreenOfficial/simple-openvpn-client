# Simple OpenVPN Client

A small, dark-themed Windows GUI for `.ovpn` profiles. It works with servers that
newer OpenVPN clients (such as OpenVPN Connect 3.x) can't talk to, for example labs
that still use older ciphers.

**Features:** profile list with one-click import, one-click switching (double-click a
profile), live log, your VPN IP + copy button, uptime timer, tray icon, automatic
config fixes (e.g. strips `explicit-exit-notify` on TCP profiles), and a built-in
first-run setup window, so there is nothing else to install by hand.

> Not affiliated with or endorsed by OpenVPN Inc. "OpenVPN" is a trademark of OpenVPN
> Inc. This app contains no VPN code of its own: it drives the official, signed
> `openvpn.exe` from OpenVPN 2.5.x. The icons are derived from the OpenVPN logo (also a
> trademark of OpenVPN Inc.); replace `app.ico` and `assets\icon-*.ico` if you'd rather not use it.

## Install

Download **`SimpleOpenVpnClient.exe`** from [Releases](../../releases) and run it. That's the
whole installer. On first run a "Setting things up" window appears (about 20 seconds,
once) while the app:

1. copies itself to `C:\Program Files\Simple OpenVPN Client`,
2. adds a Start menu entry (so it shows up in search and *All apps*),
3. registers itself in *Settings > Apps* with an uninstaller,
4. sets up the VPN engine privately inside its own folder,

then launches the installed copy. After that you can delete the downloaded exe.
To uninstall, use *Settings > Apps* (it removes the engine, shortcuts and the folder, and
asks whether to keep your saved profiles).

Windows SmartScreen may warn about an unknown publisher because the exe is not
code-signed. Click *More info -> Run anyway*, or build it yourself (below).

### Where things go

* The app and the official OpenVPN core live in `C:\Program Files\Simple OpenVPN Client`
  (engine in the `engine` subfolder).
* The OpenVPN GUI, its shortcuts, its autostart entry and its background services are
  removed/disabled, and the engine is hidden from Settings > Apps. The tray icon has
  *Remove VPN engine...* if you want to remove only the engine.
* The network driver (TAP) is registered system-wide by the OpenVPN installer; it is
  removed together with the engine.
* Profiles are copied to `%AppData%\SimpleOpenVpnClient\profiles`. Originals aren't touched.
* Updates: run a newer `SimpleOpenVpnClient.exe` and it upgrades the installed copy.

## Build

Needs only Windows (uses the .NET Framework C# compiler that ships with it):

1. Download the official `OpenVPN-2.5.9-I601-amd64.msi` into the `deps\` folder.
2. Run `build.bat` -> produces a single `SimpleOpenVpnClient.exe` with the engine embedded.

Without the MSI in `deps\`, the exe still works: it downloads the official installer on
first use and checks its digital signature before installing.
Pushing a tag like `v1.0.0` runs the GitHub Action, which does all of this and attaches
the exe to a release.

## Notes

* Needs administrator rights (to create the VPN adapter and add routes). 64-bit Windows only.
* OpenVPN is GPLv2 software by OpenVPN Inc. If you redistribute a build with the
  embedded core, you are redistributing their binary: see https://openvpn.net for the source.
* Only connect with profiles from sources you trust.

## License

MIT for this project's own code (see `LICENSE`).

## Logo

The app icon (`app.ico`, `assets/*.ico`) is based on the OpenVPN logo, which is a trademark
of OpenVPN Inc. If you publish or redistribute this project, consider replacing it with your own artwork.
