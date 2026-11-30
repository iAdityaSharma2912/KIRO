# Nivora

Nivora is a customizable Android dashboard for a computer. It is a source fork of [the upstream v0.10.2 project](https://github.com/ersinkoc/phonebox/tree/v0.10.2), with a redesigned editor and panel, a first-run setup, and an on-device command planner. The original project's [MIT license](LICENSE) and attribution apply.

## Build and start on Windows

Install the .NET 10 SDK. For the Android app, also install JDK 17 or newer and Android SDK Platform 35 and Build Tools 35.0.0. Point `ANDROID_HOME` at that SDK or configure the SDK in Android Studio.

```powershell
.\setup.ps1 -Android
.\artifacts\windows\NivoraAgent.exe
```

Open [Nivora Dashboard](http://127.0.0.1:8765/). If another agent is listening on that port, quit it or start Nivora with a different local port. Nivora stores new settings in its own Nivora profile folder.

The Android build produces `android/app/build/outputs/apk/debug/app-debug.apk`. With one Android phone authorized for USB debugging, run `adb install -r android/app/build/outputs/apk/debug/app-debug.apk`. Launch **Nivora** on the phone. Its package ID is `app.nivora.panel`. Use your own signing key for distribution and keep that key out of Git.

For Linux or macOS, `./setup.sh` builds the desktop agent into `artifacts/desktop`. Native app opening, app closing, and the Windows app catalog below require Windows.

## Personalize on first run

1. Open the dashboard. Enter names for the dashboard and the assistant.
2. Choose animated scenery with a touch-responsive puppy, scenery with a clock, or a minimal clock.
3. Choose Graphite and mint, Midnight and lilac, or Warm sand. Click **Save dashboard**.
4. Use **Personalize** in the desktop header to revisit these choices, or use **Pages** to edit widgets and layouts.

The top of **Pages** shows the latest phone status, connection type, and live laptop CPU and memory. Use its controls to refresh, open connection settings, or show a dashboard page on a connected phone. The status applies to this Nivora agent. A phone paired to another desktop agent may appear offline here.

On Android 8 or newer, open the phone's page overview and select **Add named shortcut**. Approve the launcher prompt to add a Home screen icon labeled with your assistant's name. Select the same action again after a rename to update the pinned shortcut. The system app drawer uses the Nivora app label.

The profile includes Focus and editable notes, Assistant, Controls, Apps, System, Sessions, AI Quotas, Music, Keys, Processes, World and Nightstand. The phone app includes icon-only page shortcuts. Swipe left or right on the full-screen Home to navigate.

## Use the assistant

| Example | Result |
| --- | --- |
| `Open Edge and search Charizard` | Opens a Bing search in Edge on Windows |
| `Search YouTube for Charizard` | Opens YouTube search results |
| `Open File Manager and create a new document named addy.txt` | Creates an empty file under Documents ? Nivora Files and opens File Explorer on Windows |
| `Type hello from my phone` | Sends text from the phone keyboard to the focused PC window |
| `What apps are open?` or `Close File Explorer` | Lists Windows app windows or asks which window to close |
| `Laptop slow kyun hai?` | Shows live usage when the computer is connected |

Actions that change the PC require a tap to confirm. The file action accepts leaf filenames with `.txt`, `.md`, and `.csv` extensions and refuses to overwrite existing files. The assistant uses local intent matching and allowlisted actions. Bing and YouTube receive the searches you confirm. YouTube results require selecting a video. No chat model or cloud AI credentials are required.

## Connection and permissions

Pair over an authorized USB cable first. For wireless use, enable **General ? Wi-Fi & Tailscale** on the desktop and restart the agent when prompted. A scanner supporting app links can also open the Nivora pairing QR. For a phone on another network, join the same private Tailscale network on both devices and keep both online. Enable **Tailscale only** to listen and pair on the private Tailscale address alone. Then restart the agent and connect the phone over USB once to refresh its saved pairing. Phone and PC traffic use inherited authenticated USB and pinned TLS Wi-Fi paths. If Windows blocks the new port, run the repository?s `scripts/allow-nivora-tailnet.ps1` in an administrator PowerShell with the laptop and phone Tailscale IPv4 addresses and the configured port. The rule covers that phone, laptop address and TCP port.

Trackpad input is available through the paired connection. Dictation requests microphone access when used and is set to on-device recognition in the starter layout when Android and the language support it. The inherited camera and mic widgets can be configured in General and Pages. The Apps page has a webhook inbox. Automatic capture of the complete Windows notification feed is not bundled. Unified Remote is not needed.

The ZIP contains source and Git history, with no pairing keys, personal PC paths, accounts, build binaries or private notes. See [upstream privacy details](https://github.com/ersinkoc/phonebox/blob/v0.10.2/PRIVACY.md) for inherited integrations. Nivora does not install upstream releases.

## Development

- Desktop code is under `agent/PhoneBox.Agent`.
- Android code and panel assets are under `android/app/src/main`.
- The starter layout and editor code are `nivora-profile.json`, `nivora-setup.js`, and `nivora.css` inside the panel assets.
- The paired action handler is `NivoraActions.cs`. It decodes bounded input and dispatches only supported actions.
- The upstream Git snapshot is pinned to tag `v0.10.2`. The public upstream source remains configured as `upstream` for fetching updates. Add your own remote to publish.

```sh
git status
git log --oneline -2
node tools/test-nivora-setup.cjs
```
