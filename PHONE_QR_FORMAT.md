# ZeroCable phone QR pairing

The Windows desktop client now has a **“Scanner le QR du téléphone (webcam)”** action. The phone-side app must display a QR payload in this exact format:

```text
zerocable://connect?ip=192.168.43.1&port=8080&ssid=ZeroCable&pass=your-wifi-password&name=MyPhone&deviceId=stable-install-id&signature=stable-device-signature
```

## Required fields

- `ip`: the phone's IPv4 address on its hotspot network.
- `port`: the HTTP port used by the ZeroCable phone server.
- `ssid`: the exact hotspot SSID.
- `pass`: the WPA2-Personal hotspot password (8–63 characters).
- `name`: a human-readable phone name.\n- `deviceId`: a stable random UUID generated once on Android installation and retained in private app storage. Do not regenerate it on each launch or network change.\n- `signature`: a stable identity signature/fingerprint string for the same installation. For stronger authentication, Android should eventually sign a PC challenge with a per-installation private key; a plain ID is identification, not cryptographic proof.

The Android app must URL-encode every value with `Uri.encode` / `URLEncoder` before building the query string. It must include both `deviceId` and `signature` in the QR and in reverse-mode registration/beacons. The UDP beacon format is `ZEROCABLE_DISCOVER|<url>|<name>|<profileImg>|<token>|<deviceId>`. The TCP registration endpoint must include `deviceId` and `signature` query parameters. Do not concatenate raw SSID, password, or phone name into the URI.

## Pairing sequence

1. The user enables the phone hotspot in Android settings (ordinary Android apps cannot reliably enable tethering themselves on current Android versions).
2. The phone app starts its ZeroCable HTTP server and displays the QR with the actual hotspot IP, SSID, password, server port, and device name.
3. On Windows, the user clicks **Scanner le QR du téléphone (webcam)** and presents the phone QR to the laptop camera.
4. The desktop validates the payload, installs a per-user Windows WLAN profile, requests connection to the hotspot, and waits until the phone server's TCP port is reachable.
5. The existing WebView2 client opens the phone page. Existing manual IP entry and transfer UI remain available.

## Compatibility notes

- The current Windows auto-join implementation supports WPA2-Personal/AES hotspots. WPA3-only and enterprise networks are not handled by this implementation.
- The phone hotspot must already be enabled and its HTTP server must be running before the PC attempts to connect.
- The QR contains the hotspot password. Display it only during an intentional pairing session and regenerate it when the hotspot password changes.
- The temporary WLAN XML file is deleted after the connection attempt. The installed Windows Wi-Fi profile is retained so Windows can reconnect normally.


## Two connection modes

### Mode standard — phone is the hotspot

- Enable the hotspot on Android.
- Open ZeroCable on the PC and choose **Scanner le QR du téléphone (webcam)**.
- The phone displays the `zerocable://connect?... ` QR described above.
- The PC joins the phone hotspot and opens the phone's transfer page.
- If the camera or QR is unavailable, use the manual IP field and **Connecter**. The default placeholder is only an example; enter the actual phone IP and server port.

### Reverse mode — PC is the hotspot

This mode is intended for phones whose hotspot/tethering is unreliable.

1. In ZeroCable on Windows, choose **Mode inversé : utiliser le PC comme point d'accès Wi-Fi**.
2. Windows opens **Settings > Network & Internet > Mobile hotspot**. Turn Mobile hotspot on and confirm the shared network name and password in Windows.
3. In ZeroCable, click **Actualiser le QR du PC après activation du hotspot**. The app selects the Windows Wi-Fi Direct / mobile-hotspot adapter address when available and refreshes the PC registration QR.
4. Connect the phone to the PC's Wi-Fi hotspot in Android Wi-Fi settings.
5. Open ZeroCable Android and scan the PC QR. The Android app should register its own phone IP and HTTP server port to the PC's TCP registration listener on port 8888. The PC then opens the phone's transfer page.
6. If QR registration is unavailable, keep the manual IP field and enter the phone's IP address on the PC hotspot network, followed by the phone server port if it is not 8080.

Windows controls Mobile hotspot. The desktop client opens the correct Windows settings page but does not silently enable tethering: availability depends on the PC's Wi-Fi adapter, Windows version, drivers, and whether Windows allows Mobile hotspot. If Windows cannot create a hotspot, use the standard phone-hotspot mode or a shared Wi-Fi router.

The reverse QR payload is the existing PC registration format:

```text
ZEROCABLE://<PC-hotspot-IP>:8888?token=<current-session-token>
```

The token is regenerated each time the Windows app starts. Android must submit the scanned token with the phone's IP, server port, and device name to the PC registration endpoint. The phone must already be connected to the PC hotspot before sending that registration request.


## Persistent phone recognition

The Windows client stores a permanent local registry at:

`%APPDATA%\ZeroCable\phone_devices.json`

Each record is keyed by the Android `deviceId`, not by the current IP address. It keeps the phone name, stable signature, first/last-seen timestamps, and **every distinct IP:port address observed** for that device. When the phone changes hotspot, router, or DHCP address, the new address is added to the same phone record instead of replacing the previous one. The separate manual IP autocomplete history remains available.

Important: the Windows-side registry and protocol are prepared, but the Android app must be updated to create and persist its `deviceId`/signature and send them in both QR and reverse registration. The Android source project was not part of the repository files available during this change, so end-to-end recognition cannot yet be claimed as complete. A stable random installation ID identifies an installation; it is not a hardware serial number and is not cryptographic authentication by itself.
