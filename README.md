# Nivora

Turn your Android phone into a laptop dashboard. Tap the puppy on your animated Home, check live stats, or ask your local assistant to open an app.

[Install](#install-on-windows-and-android) · [Pair](#connect-your-phone) · [Preview](#a-look-at-nivora) · [Customize](#customize-the-dashboard) · [Features](#phone-pages-and-features) · [Assistant](#use-the-local-assistant) · [Troubleshoot](#troubleshooting) · [Update](#update-an-existing-installation)

![Animated Nivora Home with a clock, a starry sky, and a puppy reacting to a tap](docs/screenshots/nivora-home.gif)

[View a still image of Home](docs/screenshots/nivora-home.png)

## A look at Nivora

The Graphite and mint theme, captured from Nivora's interface with demo data.

**Laptop dashboard** — See your phone's connection and laptop stats, then edit and preview the pages your phone shows.

![Nivora desktop editor with USB connection status, live CPU and RAM, a page list, and the Home preview](docs/screenshots/nivora-desktop.png)

**Phone assistant** — Ask for system status, search the web, or create a file from your phone.

![Nivora AI on Android with the prompt field, quick actions, and CPU and RAM widgets](docs/screenshots/nivora-assistant.png)

## Install on Windows and Android

Extract the source ZIP and open PowerShell in the `Nivora` folder. Install these first.

- .NET 10 SDK for the Windows agent. [Download .NET](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- JDK 17 and Android SDK Platform 35, Build Tools 35.0.0, and Platform-Tools for building and installing the Android app. Install the SDK packages in Android Studio's SDK Manager. Set `JAVA_HOME` and `ANDROID_HOME` if the command line cannot find them, and add the SDK's `platform-tools` directory to `PATH` so `adb` is available. [Download Android Studio](https://developer.android.com/studio)
- An Android phone with Android 5.0 or newer. The named Home screen shortcut requires Android 8.0 or newer and a compatible launcher.

Build both components and start the desktop agent.

```powershell
.\setup.ps1 -Android
.\artifacts\windows\NivoraAgent.exe
```

Open the [default laptop dashboard](http://127.0.0.1:8765/). If another desktop agent already uses port `8765`, run `.\artifacts\windows\NivoraAgent.exe --port 18765` and open the [alternate dashboard](http://127.0.0.1:18765/). Your working dashboard should say **Nivora** or show the name you chose during setup. Keep the agent running while using the phone.

Windows setup adds **Start Nivora** to your Desktop. Double-click it to start the agent in the background and open the dashboard. You can also run `Start-Nivora.cmd` from the repository. Use `.\Start-Nivora.cmd 18765` in PowerShell when running alongside another agent on port `8765`. The launcher is in the repository root.

Windows setup registers Nivora to start in the background when you sign in. Use `.\setup.ps1 -Port 18765` for an alternate-port installation, or pass `-StartWithWindows:$false` to skip registering Startup on a fresh setup. The shortcut is in your account's Startup folder and can be disabled from Windows Startup apps. Keep Tailscale running on both devices for wireless reconnection. Nivora waits for the laptop's Tailscale address if the VPN starts later.

To install the Android build, enable **USB debugging** in the phone's **Developer options**, connect an unlocked phone with a USB data cable, and approve the computer on the phone. Then run the commands below. `adb devices` should list the phone as `device`.

```powershell
adb devices
adb install -r .\android\app\build\outputs\apk\debug\app-debug.apk
```

Open **Nivora** on the phone. The Android package is `app.nivora.panel`. If you already have a matching Nivora APK, you can use its path in the `adb install -r` command and build just the agent with `.\setup.ps1`.

On Linux and macOS, run `sh ./setup.sh` and then `./artifacts/desktop/NivoraAgent`. Windows app search, opening, closing and the desktop input workflows described here are documented for Windows.

## Connect your phone

### USB

Keep the phone connected and open Nivora. In the desktop dashboard, open **Pages** and check that your phone model appears with **USB** as the connection type. **USB attached · open Nivora** means the cable is detected and the dashboard is waiting for a live connection from the app.

### Same Wi-Fi

1. Put both devices on the same local network. On the laptop open **General → Wi-Fi & Tailscale**, enable **Let the phone connect without the USB cable**, and leave **Tailscale only** off for local Wi-Fi.
2. Click **Save**, then **Restart to apply** if offered. Plug the phone in once with Nivora open to send it the new pairing details. For cable-free pairing, use **Pair a phone over Wi-Fi** and open the QR link with a phone camera or scanner that supports app links.
3. Unplug USB and keep Nivora open. Check **Pages** for a live phone, then try **Show Home on phone**.

### Different networks with Tailscale

1. Install Tailscale on both devices and join the same private tailnet. Keep the laptop awake, the Nivora agent running, and Tailscale connected on both sides. [Get Tailscale](https://tailscale.com/download)
2. In **General → Wi-Fi & Tailscale**, enable wireless access and turn on **Tailscale only** to bind Nivora to the laptop's Tailscale address. Choose a free wireless port, for example `18766`. Save and restart. The wireless port is separate from the laptop dashboard port.
3. Refresh the saved pairing by connecting the phone over USB once with Nivora open. Check that **Addresses offered to the phone** shows the laptop's Tailscale address.
4. Unplug USB, move the phone to mobile data or another Wi-Fi network, and reopen Nivora. Verify live CPU/RAM on the phone and **Tailscale** as the connection type on the laptop. A refresh while USB is still attached only verifies the cable path.

If Windows Firewall blocks a private Tailscale connection, the repository includes [`scripts/allow-nivora-tailnet.ps1`](scripts/allow-nivora-tailnet.ps1). Run it from administrator PowerShell with the laptop and phone Tailscale IPv4 addresses and the wireless port configured in Nivora. It scopes the rule to that pair of addresses, the Tailscale interface and the selected TCP port.

```powershell
.\scripts\allow-nivora-tailnet.ps1 -LaptopAddress "<laptop Tailscale IPv4>" -PhoneAddress "<phone Tailscale IPv4>" -Port 18766
```

## Customize the dashboard

1. In **Make it yours**, enter a dashboard name and an assistant name, such as **KIRO**.
2. Choose **Animated scenery and puppy**, **Animated scenery and clock**, or **Minimal clock**. Tap the puppy on the phone to interact with it. Choose **Graphite and mint**, **Midnight and lilac**, or **Warm sand** and click **Save dashboard**.
3. Use **Personalize** to change those choices later. In **Pages**, pick a page to add, resize or move widgets, drag pages to reorder them, and check the result with **Live preview**. The first page is Home. Click **Save** to apply your edits. Use the page list's **Export** or **Import** to move layouts between installations.

The **Pages** overview shows the phone's model, connection type, and live laptop CPU and RAM. When a previously connected phone goes offline, it shows when it was last seen. Use **Refresh status**, **Connection settings**, **Show Home on phone**, or **Show assistant on phone**. Page-opening buttons require a live phone and the corresponding enabled page. Use **General → Phones** to name devices and choose which pages each device sees. The dashboard also has **Shortcuts**, **Rules**, **Webhooks**, and **Advanced** settings.

Click **Pages → Connect phone** if the phone goes offline. With an authorized USB cable, Nivora can open the Android app for you. For wireless, open Nivora on the phone and leave it onscreen while the dashboard checks for a live connection. Use **Pair over Wi-Fi / Tailscale** if the phone needs a fresh pairing.

On the phone, swipe between pages. To see them together, long-press an empty area or use the grid control when it is visible to open **All pages**. Tap a tile to jump to that page. The full-screen starter Home hides the bottom controls. Other starter pages use icon-only shortcuts.

To put your assistant's name on a Home screen icon, open **All pages → Add named shortcut** and approve the launcher prompt. Repeat that action after renaming the assistant to update its shortcut. The Android app drawer lists the app as **Nivora**.

## Phone pages and features

The layout editor includes **141 widgets** and **30 templates**.

| Page | What you can do |
| --- | --- |
| Home | View full-screen animated scenery, interact with the puppy, or use a clock layout. |
| Focus | Run a Pomodoro or timer, review focus history, and edit the shared note. |
| Assistant | Get live system and app information, open apps, search the web, create a text file, and send typed text. |
| Controls | Move, click, and scroll with the trackpad. Tap dictation to send recognized text to the active PC input. See mic and camera activity status. |
| Apps | Search the installed Windows app list, open apps, and select an open window to close. Read the webhook notification inbox. |
| System | View laptop CPU, memory, and other available system and battery readings. |
| Sessions and AI Quotas | View available session, GitHub, and quota widgets when their data sources are configured. |
| Music and Keys | Control playback and volume, and run configured keyboard or action shortcuts. |
| Processes | Inspect running processes and their system usage. |
| World and Nightstand | Check world clocks, forecasts, calendars, and bedside widgets. Configure the relevant widget sources in Pages. |

- **Sync a note.** On the laptop go to **Pages → Focus**, edit the Note widget and click the top **Save**. On a connected phone, open **Focus** to see the same note. You can also edit it on the phone and use the note's own **Save**.
- **Type with the phone keyboard.** Focus a text field on the laptop, enter `Type your text` in the assistant using Android's keyboard, and approve the action on the phone. This sends the text to the focused PC window. You can also use dictation on **Controls**. The starter dictation widget requests microphone permission and uses on-device recognition when the Android version, recognition service, and language support it.
- **Open or close an app.** In **Apps**, refresh if needed, search for the installed app, and tap to open it. Under open windows, use the close action on the window you want. An app with unsaved work may show a save prompt on the laptop.
- **Send a notification.** In the laptop's **Webhooks** tab, click **Send a test notification**, then view the inbox on the phone's **Apps** page. Configured webhooks can send more notifications. The standard Windows notification center and its full message history are outside this integration.
- **Configure extra camera or mic widgets.** The starter Mic / Cam tile shows activity status. For an IP camera feed, add an RTSP source and set up `ffmpeg` in General, then add a Camera widget in Pages. The separate Windows phone-as-mic integration uses USB, Android 11 or newer and a virtual audio cable. See the Phone microphone card in General.

## Use the local assistant

Open the assistant page, type a request, and tap **Ask**. Review and approve any proposed change to the computer. It matches supported intents locally and uses the paired agent to execute supported actions. It requires neither an LLM nor an AI API key. Web or video searches go to the configured service when you approve them.

| Try this | What happens |
| --- | --- |
| `System status` | Reads live CPU and memory from the paired laptop. |
| `What apps are open?` | Lists open Windows app windows. |
| `Open Calculator` | Opens an installed app found in the Windows catalog. |
| `Close File Explorer` | Offers a matching open window to close. |
| `Open Edge and search Charizard` | Opens a Bing search in Edge on Windows. |
| `Search YouTube for Aarzu song` | Opens YouTube search results. Select the video there to play it. |
| `Open File Manager and create a new document named addy.txt` | Creates an empty file inside **Documents → Nivora Files** and opens that folder on Windows. |
| `Type hello from my phone` | Types into the focused desktop text field. |

File creation accepts a filename ending in `.txt`, `.md`, or `.csv`. The action preserves existing files. For a multi-step request outside these supported patterns, use separate requests for the supported steps.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| No phone connected | Open Nivora on the phone and the matching Nivora dashboard in the browser. A connection to a separate, older desktop agent does not populate this dashboard. Give the status a few seconds to update or click **Refresh status**. |
| No device or `unauthorized` in `adb devices` | Unlock the phone, check USB debugging, approve the prompt, and try a known data cable or another USB port. |
| Phone shows USB attached only | Open Nivora in the foreground and confirm that you installed `app.nivora.panel`. |
| Wireless stops when you unplug USB | Enable wireless, save and restart, then refresh the pairing over USB. Check the offered address, the configured wireless port, and any firewall or tailnet access rules for that port. For remote use, verify Tailscale is connected on both devices and test on a different network again. |
| A page or note is missing | Verify the page is enabled and included under **General → Phones**. Save the desktop changes, confirm the phone is live, and reopen the page. |
| APK update reports a signature mismatch | Obtain a build signed with the same key to keep the app's data. If you choose a fresh installation instead, prepare to pair and set up the app again. |

## Update an existing installation

Export any layouts you want to keep as a backup. Stop the running agent, build the updated desktop source, and relaunch on the same port with the same profile. On Windows the default config lives in `%APPDATA%\Nivora\config.json`. If you use `--config`, keep passing the same path. For Android code changes, rebuild the APK and use `adb install -r` with a matching signing key. Reopen the dashboard and verify live device status.

The ZIP includes source and Git history. Local build outputs, pairing keys, signing keystores, private settings and notes are kept outside it. Use the [privacy guide](PRIVACY.md) for integration details.

<details>
<summary>Documentation languages</summary>
<p>
  <a href="docs/README.ar.md">العربية</a> · <a href="docs/README.cs.md">Čeština</a> · <a href="docs/README.de.md">Deutsch</a> ·
  <a href="docs/README.el.md">Ελληνικά</a> · <a href="docs/README.es.md">Español</a> · <a href="docs/README.fr.md">Français</a> ·
  <a href="docs/README.hi.md">हिन्दी</a> · <a href="docs/README.id.md">Bahasa Indonesia</a> · <a href="docs/README.it.md">Italiano</a> ·
  <a href="docs/README.ja.md">日本語</a> · <a href="docs/README.ko.md">한국어</a> · <a href="docs/README.nl.md">Nederlands</a> ·
  <a href="docs/README.pl.md">Polski</a> · <a href="docs/README.pt.md">Português</a> · <a href="docs/README.pt-BR.md">Português (Brasil)</a> ·
  <a href="docs/README.ro.md">Română</a> · <a href="docs/README.ru.md">Русский</a> · <a href="docs/README.th.md">ไทย</a> ·
  <a href="docs/README.tr.md">Türkçe</a> · <a href="docs/README.uk.md">Українська</a> · <a href="docs/README.vi.md">Tiếng Việt</a> ·
  <a href="docs/README.zh.md">简体中文</a> · <a href="docs/README.zh-Hant.md">繁體中文</a>
</p>
</details>

## Development

Nivora is based on the [upstream v0.10.2 project](https://github.com/ersinkoc/phonebox/tree/v0.10.2) and carries its [MIT license](LICENSE).

- Desktop agent and editor live in `agent/PhoneBox.Agent`.
- Android sources live in `android/app/src/main`. The starter layout and personalization assets are `nivora-profile.json`, `nivora-setup.js`, and `nivora.css` under `assets/www`.
- The paired action handler is `agent/PhoneBox.Agent/NivoraActions.cs`.
- The `upstream` remote tracks the public upstream project. Add your own remote to publish your fork.
- The Pages workflow builds the browser demo. To deploy it on push, enable GitHub Pages with GitHub Actions as its source and set the repository Actions variable `NIVORA_PAGES_ENABLED` to `true`.

```sh
git status
git log --oneline -5
node tools/test-nivora-setup.cjs
```
