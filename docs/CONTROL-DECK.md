# Control Deck implementation and verification

The requested scope includes every item in the proposed control catalog. Existing widgets remain available.
This document tracks implementation and evidence; a catalog entry or demo is not proof of a native integration.

## Requirements

| Group | Required capabilities | Implementation / evidence |
|---|---|---|
| Audio mixer | Per-application mixer, pinned application fader, device volume, stereo balance, meters, emergency mute, mics off / camera off | Native Windows implementation; isolated silent-session write/readback passed without changing other sessions or device levels |
| Microphone / devices | Microphone volume/mute, input/output selection, push-to-talk, audio scenes, ducking | Implemented; lease expiry/overlap/restoration tests pass; physical microphone/default-device mutations deliberately not exercised during active work |
| Music | Player selection, transport, seek, shuffle/repeat, playlists, queue/favorites, soundboard, sleep timer | Implemented; Spotify PKCE, disconnect, rate-limit and URI tests pass; actual Spotify account connection remains user setup |
| Application controls | Running application dock, keys, macros, window layouts, desktops, projects/folders, snippets, presentations | Implemented with computer-configured bindings; foreground/window/presentation actions need the corresponding running application |
| Display / system | Brightness, display profiles, power plans, work/focus profiles, lock/display off, sleep/restart | Implemented; destructive power actions require opt-in and a single-use hold nonce; power and display mutations not executed during active work |
| OBS | Input mixer, scenes, source visibility, recording/streaming, replay buffer, transitions, virtual camera | Implemented; WebSocket fixture verifies native protocol requests and resource validation; browser mute interaction passes |
| Meetings | Meeting shortcuts, Discord shortcuts, microphone/camera indicators, meeting profiles/timers | Implemented; timer persistence browser test passes; app shortcuts require user-specific bindings |
| Development / automation | Build/test tasks, dev servers, services, Docker, GitHub workflows, scripts, Home Assistant scenes | Implemented, reusing existing Docker/HA widgets; owned-process stop test preserves unrelated processes; workflow dispatch and service mutations require configured targets |
| Advanced audio / protocols | Application routing, external mixer, MIDI, OSC, PC-audio listening on the phone | Implemented with explicit dependencies/opt-ins; MIDI/OSC encoding tested; external hardware, Voicemeeter and listening playback require separate live validation |
| Product integration | Widget catalog/options, setup editor, templates, phone/LAN proxy, demo, documentation | 113 widgets and 30 templates; private settings/token routes excluded from LAN; 40 browser tests pass, including settings persistence and portrait/landscape layout |
| Validation | Unit/API tests, browser interactions, native Windows checks, Android lint/build, release/installed proof | 245 .NET tests and 40 browser tests at 0.8.0, Android lintDebug/assembleDebug, both .NET target builds and installer regression checks pass; release/installation require the published-artifact checks below |

## Local verification (2026-11-10)

- Both .NET targets compile with zero warnings and zero errors; the full .NET suite passed 245 tests at 0.8.0. An earlier
  concurrent build run hit the existing PowerShell child-startup timeout test; its isolated rerun and the final full
  suite passed. The test was not skipped or weakened. OBS tests also cover the explicit loading response during slow discovery and wait for the measured controls before asserting their contents.
- HTTP fixtures serialize port allocation/start and use distinct ports; a sixteen-listener contention test covers parallel startup. Fixtures close their listener once: calling Stop followed by Close can rebind an already removed endpoint in the Unix HttpListener implementation. Owned-process fixture cleanup waits for bounded Windows descendant handle teardown.
- All 40 Playwright tests pass, including application fader isolation, output selection, PTT release, disabled
  unsupported controls, OBS mute, Spotify queue, persistent meeting timers, private settings/public-config separation,
  catalog construction and 780px/360px layouts. Screenshots were inspected for both orientations.
- Android `lintDebug assembleDebug` succeeds. The installer regression verifies signature/error failures preserve
  the installed application and successful upgrades work.
- A separate Windows agent using an isolated config discovered nine devices and twenty-four sessions. A silent WAV
  generated one owned test session; setting it to 35%, reading back and restoring succeeded. All device levels and
  unrelated application session levels remained unchanged. Its loopback endpoint supplied 48 kHz stereo 32-bit float
  audio; no captured audio was saved. First state response was approximately 1.1 seconds during hardware discovery.
- Spotify authentication/account playback, external MIDI hardware/OSC receiver, Voicemeeter, routing migration and
  physical-phone audio playback are not established by these local checks. Power, service, foreground-window and
  display mutations were not run against the user's active work.

For publication, follow [RELEASING.md](RELEASING.md): exact-commit CI, native builds/smokes, signed APK, release tag,
checksums/provenance, downloaded Windows-binary smoke and physical-device version/preservation checks. Unit tests,
preview data and catalog entries do not replace those checks.

## Setup

1. Open desktop settings and create any executable, folder, text or macro shortcuts in **Deck**.
2. Open **General → Control Deck**, add bindings, choose a kind and enter the target described by the inline hint.
   A binding ID identifies the control; executable paths, arguments and credentials are not sent to the phone.
3. Use **List device, monitor and MIDI IDs** to identify actual hardware. Discovery of some DDC/CI displays can take
   several seconds; refresh the list after discovery finishes. Unsupported monitor brightness displays as unavailable.
   On Linux the displays come from KDE Plasma (6.2 or later): the same ones and levels as its own brightness slider,
   through PowerDevil's `org.kde.ScreenBrightness` and `busctl`. Other desktops list none for now.
4. Add a template or individual widgets under **Pages**, enable needed control permissions, then Save. Template
   creation does not install external applications or create executable bindings automatically.

Audio profiles capture endpoint volumes/mutes, per-application volumes/mutes and all Windows default-device roles.
Application levels match active application names rather than temporary session IDs; closed applications are skipped.
Applications with several sessions receive the captured application level. Explicit input/output overrides apply after
captured roles. Captured levels and ordered action IDs can be edited in settings. A routine-only profile can contain
just action IDs. Missing explicit devices are rejected before audio levels are changed; subsequent native failures can
still leave a partially applied profile and are reported as failures.

Push-to-talk temporarily unmutes the selected microphone. Release, page hiding, window blur, lost capture or lease
expiry restores its original mute state. Renewals expire after three seconds without contact, with a maximum continuous
hold of sixty seconds. Overlapping holds share the original state. Ducking lowers other audio sessions while an unmuted
microphone has a signal, and preserves manual volume changes when restoring. It is not a noise gate or speech recognizer.

**Emergency mute** mutes every controllable output and microphone. **Mics off, camera off** mutes only the
controllable microphones, leaves the speakers exactly as they were, and stops the OBS virtual camera (`StopVirtualCam`,
so a stopped camera is never started). Both hold push-to-talk off: a held talk key is dropped, and a microphone that
refuses the mute is retried and closed to push-to-talk until the mute lands. The camera step needs OBS connected
(Settings › OBS) but not the OBS widget's control option. A physical webcam is not touched: turning one off on
Windows takes admin rights or disabling its driver. The phone shows what happened to each part, and says
**Camera not turned off** when OBS is not connected or did not stop the virtual camera.

The music sleep timer fades matching application sessions over its final thirty seconds, pauses the selected player,
then restores volume. A manual volume adjustment takes ownership away from the fade. Players without a matching
application audio session can still be paused; their volume cannot be faded. Soundboard files and radio streams play
on the computer: Windows plays them itself, Linux and macOS through `ffplay`, `mpv` or `vlc` (whichever is installed;
the output device setting applies on Windows, and on Linux when `pactl` lists that output: the player gets
`PULSE_SINK`, plus `--audio-device=pulse/…` for mpv and `--aout=pulse` for VLC; an output that is not there plays on the
default one). Radio targets are direct HTTP(S) audio streams, or HLS (`.m3u8`)
manifests on Windows, not playlist webpages.

## Optional integrations

| Integration | Computer setup | Feedback and limits |
|---|---|---|
| Spotify | Create an app in the Spotify Developer dashboard, save Client ID, click Connect, register the exact loopback redirect address, then follow the sign-in link | PKCE; credentials stored next to config in a private token file. No automatic browser login during polling. Playback depends on Spotify account/API permissions and an active player. No account has been connected during development. |
| OBS | Enable obs-websocket, configure its URL/password in existing OBS settings and enable control on an OBS widget | Inputs, sources and transitions are discovered; unsupported features remain disabled. OBS control permission applies across OBS widgets. |
| Application routing | Windows: install [SoundVolumeView](https://www.nirsoft.net/utils/sound_volume_view.html), set its executable path and configure process/output ID bindings. Linux: nothing to install beyond `pactl`; the target is the application's name or process name (`firefox`, `discord`; a `.exe` suffix is ignored, so a control set up on Windows works) and the output is a sink name from the Output selection list | Windows: successful helper exit is shown as **Routing requested**; it is not independent proof that a running application migrated its stream. The helper is not bundled. Linux: the application's streams playing now are moved with `pactl move-sink-input` and the result is checked per stream; an application that plays nothing reports **Not playing**. Only streams playing now move; the application's next streams use that output when the sound server restores stream targets (WirePlumber's `stream.restore-target`, PulseAudio's `module-stream-restore`), which both do by default. |
| Virtual mixer | Install/start Voicemeeter and set the path to its matching 64-bit Remote DLL | Measured Strip/Bus gain and toggle values; missing engine/DLL displays unavailable. Third-party binaries are not bundled. |
| MIDI | Choose an actual output port ID | Wire-order channel message bytes, e.g. `B0 07 {value}`. Values 0–127. Note pads send note-off after 120 ms. SysEx is excluded. |
| OSC | Configure host:port and address such as `/volume` | Sends the binding's whole-number value as one float argument using network byte order. UDP delivery is not an acknowledgment from the receiving device. |
| GitHub workflows | Install/sign in to `gh`; configure owner/repo, workflow filename and optional ref | Dispatch success means accepted by GitHub CLI, not a completed workflow. |
| Services | Configure the actual Windows service name and start/stop/restart | Reads real service state; restart waits for stop/start state transitions. Permission failures are reported. |
| Docker / Home Assistant | Configure their existing integrations and widget control permissions | Existing container and entity/scene controls remain available; no duplicate daemon or account is introduced. |

### Plex (Caldera Amp)

The Plex queue and Plex playlists widgets show what is playing on a Plex Companion player and start Plex playlists on it.

Plex control needs a Plex Companion player such as Caldera Amp on this computer. Start Caldera Amp once and sign in; it keeps running in the background and has no window to keep open. Plexamp on this computer works with the regular media widgets instead. Paste your Plex server address and your X-Plex-Token.

- Settings: open **Control Deck** in desktop settings, then **Plex music control**. Enter the server address and the token, keep the player address at `http://127.0.0.1:32500` unless your player listens elsewhere, then use **Check Plex connection**. To add a playlist, add a control of kind `plex-playlist`, press **Load Plex playlists** and choose one.
- The server address can be a computer on the internet behind a reverse proxy, not only one on your network. The token is sent to that server only, never to the player. Neither the address nor the token goes to the phone, and the phone sends only an id.
- The agent talks to the server you entered and to the player address. It does not use `plex.tv` and does not start any program.
- PhoneBox reads and controls Plex only while an enabled page shows a Plex queue or Plex playlists widget, or while you use the Plex section of the settings page. Hide the page and it stops on the next poll. The settings page sends a request only when you press **Check Plex connection** or **Load Plex playlists**, or when you open a Plex playlists widget's options and no list is loaded yet. These requests use the settings you saved: with unsaved Plex fields the page asks you to save first.
- Caldera Amp listens on all network interfaces and accepts Plex Companion commands without a token. That is Caldera's own behavior, not PhoneBox's: anyone on your local network can control it. PhoneBox opens no port and does not pass the player's address on.
- The queue widget shows the current track and the next 30. Covers, the rating button and a generic music source are not part of this step.

Tasks and development servers use executable shortcut IDs. Only processes launched by that binding are stopped;
output is bounded to the latest 64 KiB and readable only from desktop settings. Task timeout is thirty minutes;
development-server timeout is twenty-four hours. Foreground shortcuts type/send keys to the current application;
configure application/global shortcuts appropriately. Presentation bindings target PowerPoint or LibreOffice.

## Platforms and connection behavior

The full native audio/session/device, DDC/CI, Windows service/window/display/power, MIDI and loopback
implementation targets Windows. On Linux with `pactl` (PulseAudio, or PipeWire through pipewire-pulse; the package
is `pulseaudio-utils` on Debian, Ubuntu and Fedora and `libpulse` on Arch) the audio
controls work too: every output and microphone with its volume, mute and channel balance, per-application volume
and mute, and switching the default output and microphone, so the application mixer, application and device
volume, balance, microphone, push-to-talk, emergency mute, audio profiles and output/input selection widgets work.
Linux has one default device per direction, so all three Windows roles follow it. Monitor sources and streams a
module made (the loopbacks of a virtual mixer, a combine sink) are left out; virtual sinks (`module-null-sink`)
are listed as outputs, so the channels of a virtual mixer such as
[KORVEX Audio Console](https://github.com/mikicolmena/KORVEX-Audio-Console) (local, MIT) show up as faders. Level meters
on Linux are off by default: **Show sound levels on Linux** in the Control Deck
settings turns them on (KDE Plasma shows the captures as microphone use, so it is a choice). They use `parec` (same
package as `pactl`): while an enabled page holds a widget that draws meters
(application mixer, application volume, device volume, channel balance, audio levels) and the phone's deck widgets ask
for levels (the desktop settings page never does), one `parec` per output (the source listed as its monitor) and per
playing application stream (`--monitor-stream`; a paused one gets 0) reads 8 kHz audio and keeps only the loudest
sample of the last second, the same linear 0–1 peak Windows reports. Between state requests the meters move with
`GET /api/controls/levels` (ids and peaks only, allowed over Wi-Fi like the state): the phone asks about ten times a
second while a widget with meters is on the page on screen and the panel is in front, not on its night screen and not
dimmed, and backs off after an error. Every phone shares one reading kept for 100 ms; on Linux it reads only the meters
already running (the last 150 ms), so asking starts nothing. They stop about five seconds after the phone stops
asking, at once when their output or stream goes away, and at most 32 run; a capture that ends at once is not retried
for five seconds. Microphones are never read: an output without a listed monitor gets no meter, and the captures carry
`node.dont-reconnect`, so PipeWire leaves them unlinked rather than moving them to the microphone when their output or
application goes away. That property is PipeWire's, so meters start only when `pactl info` names a server "on
PipeWire"; under PulseAudio itself no capture starts and the levels stay at 0. KDE Plasma still lists any monitor capture as "using the microphone" in its tray (as it does for
other mixers' meters), so the indicator shows PhoneBox while the meters run. Ducking, which waits for signal on a
microphone, does not start on Linux. On macOS, on Linux without `pactl`, and on Linux
where `pactl` has not yet reached a sound server (PipeWire without pipewire-pulse), master volume/media controls
remain available. Once `pactl` has answered, a sound server that stops answering shows the audio widgets as
unavailable. On Linux/macOS soundboard/radio
actions use installed `ffplay`, `mpv`, `cvlc`/`vlc` (plus macOS `afplay` for local soundboard files) when found on
`PATH`. Configured executable tasks, OSC and account integrations are portable when their corresponding programs and
APIs are available. Do not interpret cross-platform compilation as native feature parity.

Listening is an explicit desktop opt-in and a user-started phone action. It streams default-output loopback PCM to the
phone (on Linux the default output's monitor through `parec`, on PipeWire only, as 16-bit stereo; silence is not sent), stops when its widget leaves view, and allows at most two listeners. The agent streams only to a phone that shows a Listen to PC audio widget on an enabled page, and a slow phone gets the newest audio (old packets are dropped) rather than a growing delay. On Linux the opt-in is its own switch (`controls.linuxListening`, off by default), and KDE Plasma's tray shows the capture as microphone use. Enabling it does not reroute other apps.
Listening and all control requests retain existing USB/LAN authentication boundaries. Spotify sign-in and private task
output are not exposed over LAN. Long control POSTs have a thirty-second phone timeout; after a submitted command
loses its response, the app reports an unknown result rather than retrying a possibly non-idempotent action over Wi-Fi.

## Boundaries

- Phone requests identify configured actions and resources. Executable commands, local file paths and credentials
  stay on the computer.
- Optional integrations expose their setup and capability state. Missing devices/accounts are not represented by
  fabricated values or successful no-op actions.
- Native Windows functionality and Linux/macOS functionality are reported separately.
- Destructive power actions require an explicit hold/confirmation interaction. Device controls use the actual
  selected device identity. Push-to-talk must restore the previous microphone state after release, disconnect or timeout.
- Live validation must preserve the user's active work and restore temporary audio changes.
