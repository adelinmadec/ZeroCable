# ZeroCable phone QR pairing

The Windows desktop client now has a **“Scanner le QR du téléphone (webcam)”** action. The phone-side app must display a QR payload in this exact format:

```text
zerocable://connect?ip=192.168.43.1&port=8080&ssid=ZeroCable&pass=your-wifi-password&name=MyPhone
```

## Required fields

- `ip`: the phone's IPv4 address on its hotspot network.
- `port`: the HTTP port used by the ZeroCable phone server.
- `ssid`: the exact hotspot SSID.
- `pass`: the WPA2-Personal hotspot password (8–63 characters).
- `name`: a human-readable phone name.

The Android app must URL-encode every value with `Uri.encode` / `URLEncoder` before building the query string. Do not concatenate raw SSID, password, or phone name into the URI.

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
