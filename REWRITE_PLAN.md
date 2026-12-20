# ZeroCable Windows Client — Clean Rewrite Plan

## Goal
Rebuild the Windows desktop client as a clean, modular .NET 8 WinForms application while preserving the current product behavior, appearance, branding, and packaging. This branch is isolated from `main` until parity and build checks pass.

## Non-negotiable preservation
- Keep the existing `app.ico` as the sole Windows executable, installer, and shortcut icon.
- Preserve the existing ZeroCable visual identity, colors, layout, button labels, and ARLYX brand asset.
- Keep the QR scanner compact: 540x500 window, preview capped at 480x360.
- Keep WebView2 embedded; never replace the in-app transfer experience with an external browser.
- Preserve the standard phone-hotspot mode and reverse PC-hotspot mode.
- Preserve QR scanning, manual IP/port connection, IP autocomplete/history, saved phone registry, automatic reconnect, and transfer page navigation.
- Preserve existing Android QR compatibility: legacy `ip` QR, current `did` / `deviceId` QR, URL-encoded SSID/password/name, open hotspot password, WPA2 password.
- Identify a phone by stable DeviceId, not by IP. Treat saved IP addresses as candidates only and refresh them after discovery.
- Preserve UDP discovery on port 8888 and the existing beacon format; preserve TCP registration/reverse-mode flow.
- Preserve ZIP handling, file explorer, file previews, and all existing transfer functions exposed by the current phone web interface.
- Keep Windows self-contained x64 publishing and Inno Setup installer output.

## Target architecture
- `App/`: startup, dependency composition, application lifetime, settings.
- `UI/`: main window, reusable controls, theme, dialogs, QR scanner.
- `Core/Models/`: typed connection, device, transfer, and settings models.
- `Core/Services/`: connection orchestration, device identity/registry, retry policy, diagnostics.
- `Networking/`: Wi-Fi profile management, gateway/subnet discovery, UDP beacon listener, TCP/HTTP probes, reverse registration.
- `Browser/`: WebView2 initialization, navigation, lifecycle, error reporting.
- `Storage/`: atomic JSON persistence, remembered devices, IP history, app settings.
- `Infrastructure/`: process execution, Windows network adapters, logging.
- `Tests/`: unit tests for QR parsing, URI decoding, profile XML, identity matching, IP validation, and reconnect decision logic.

## Rewrite sequence
1. Inventory the current Windows client and record every user-facing feature, button, action, persisted setting, and network protocol.
2. Create testable core models and services before rebuilding the UI.
3. Rebuild QR parsing and connection orchestration with explicit stages and actionable diagnostics. A QR decode success must never be confused with a network connection success.
4. Rebuild network discovery with DeviceId-first validation, stale-IP fallback, gateway selection bound to the active SSID, UDP discovery, and subnet fallback.
5. Rebuild persistent device registry and manual IP history with atomic writes and schema-versioned JSON.
6. Rebuild WebView2 lifecycle and navigation without changing the embedded-browser behavior.
7. Rebuild the main UI and compact scanner using the current icon and brand assets.
8. Restore reverse PC-hotspot registration, manual connection, transfer controls, previews, ZIP behavior, and other inventoried functions.
9. Add automated tests, build the portable app and installer, and compare feature parity against the inventory.
10. Merge to `main` only after CI succeeds and the installed-PC workflow is ready for a real TECNO SPARK 20 test.

## Reliability requirements
- Every pairing stage reports a distinct state: QR captured, payload validated, Wi-Fi connected, phone identity discovered, server reachable, WebView2 page loaded.
- Do not silently restart the camera after a connection error without displaying the exact failed stage and preserving the scanned QR data for retry.
- Do not bind a gateway to a different active Wi-Fi adapter/SSID.
- Do not assume that a TCP port opening proves phone identity; match DeviceId through the supported beacon/registration protocol wherever available.
- Use bounded timeouts, cancellation, and structured logs. Never block the WinForms UI thread.
- Never delete or recreate a saved WLAN profile on every scan. Refresh it only when credentials are demonstrably stale.
- Preserve the last known good installed version until the replacement installer has passed CI.
