# Fjord Glass

**A macOS-inspired glass treatment for Telegram Desktop on Windows.**

Fjord Glass brings translucent panels, traffic-light window controls, and a floating layout
to Telegram Desktop. Telegram is the first step in a project to bring more macOS-inspired
interface options to Windows users. See the [roadmap](#roadmap).

## What it does

- **Traffic-light window buttons** (close, minimize, zoom) in the top-left corner, always in colour.
- **No Windows title bar.** The chat list starts at the very top, like Telegram for macOS.
- **Folders lifted** right under the traffic lights.
- **Rounded glass cards** for the folder rail and the chat list, with corners that follow the window's rounded corners.
- **A soft white sheen** along the top edge, like macOS windows.
- **Floating header and compose controls.** The chat title, the header buttons, the attach button, the message field and the mic button float over the chat background instead of sitting on bars.
- **A tab bar under the chat list:** Contacts, Calls, Chats, Settings.
- **A settings button** (sliders icon) at the bottom of the folder rail. It opens Telegram's main menu.
- **Your wallpaper shows through** Telegram, blurred like macOS vibrancy.
- **Drag the window from any empty gap**, double-click to zoom. Resize from the edges.
- **Theme-aware layout.** It finds Telegram's panels from the window's colours and geometry.
- **Smooth when you move or resize the window:** it follows Telegram's own window events, so nothing lags behind.

## Requirements

- Windows 10 or 11, 64-bit
- Telegram Desktop (the Microsoft Store version or the one from telegram.org)
- .NET Framework 4.8 or later

## Install

1. Open the [latest release](https://github.com/gammaxadmin/fjord-glass/releases/latest).
2. Download `TelegramFjordGlass-Setup.exe` and run it.
3. Open Telegram Desktop to use Fjord Glass.

The current installer is unsigned. You can also [build it from source](#build-from-source).
Setup installs the helper for your Windows user in `%LOCALAPPDATA%\TelegramFjordGlass`
and registers it to start at sign-in. It applies the overlay when Telegram is open.

## Uninstall

Press **Win + R** and run:

```
"%LOCALAPPDATA%\TelegramFjordGlass\TelegramFjordGlass.exe" --disable
```

This stops the helper, restores Telegram's normal window and removes the auto-start entry.
After that you can delete the `%LOCALAPPDATA%\TelegramFjordGlass` folder.

## Options

Put these files in `%LOCALAPPDATA%\TelegramFjordGlass`:

| File | Effect |
|---|---|
| `opacity.txt` | How see-through Telegram is over the blurred wallpaper. Either a number from 140 to 255 or a percentage such as `80%`. The default is 200. |
| `keep-titlebar` | An empty file with this name keeps the normal Windows title bar. |
| `apply-update.txt` | Local developer hook. The helper launches `TelegramFjordGlass-Mac-Setup.exe` from the same folder if its hash differs from the installed helper. |

## How it works

Fjord Glass runs as a separate Windows process. It uses Windows window controls and overlays
to apply the glass effect.

- puts a blurred copy of your wallpaper behind Telegram's window and makes the window slightly see-through
- removes the Windows title bar and rounds the window corners
- draws transparent overlay windows on top of Telegram: the cards, capsules, traffic lights and tab bar
- samples Telegram's rendered window pixels to find where its panels are
- sends clicks on its own buttons on to Telegram: the folders, the settings button and the tabs

**Privacy.** Processing is local. The helper normally samples pixels in memory. The diagnostic
request below can save screenshots and window titles to the local state folder.

## Troubleshooting

- `%LOCALAPPDATA%\TelegramFjordGlass\status.txt` shows what the helper is doing right now.
- `crash.txt` (if present) contains error details.
- `events.txt` lists recent layout changes.
- For a full diagnosis, create an empty file named `snapshot.request` while Telegram is open.
  The helper writes `layout.txt`, `snapshot.png`, and `telegram.png` to that folder.
  Put `nopng` in the request for a text-only report. Review and redact private information before sharing any of these files.

## Build from source

You don't need Visual Studio. Windows already ships with a C# compiler:

```
build.cmd
```

This creates `dist\TelegramFjordGlass-Setup.exe`. GitHub Actions builds and runs the rendering
self-test on pushes to `main` and on pull requests. The installer is available in each successful
run's artifacts. Attach it while drafting a release so it is available as soon as the release is published.
The workflow also attempts to attach an installer when a published release has no installer asset and allows uploads.

## Roadmap

- [x] Telegram Desktop: macOS-style glass, traffic lights, floating controls, tab bar
- [ ] Settings window to change options without editing files
- [ ] Code signing (no more SmartScreen warning)
- [ ] More macOS-style experiences for Windows apps

Ideas and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Credits

Created and maintained by [**@gammaxadmin**](https://github.com/gammaxadmin).

**Claude Opus 5.5 by Anthropic** was the primary AI development partner for design,
implementation, and debugging. [Claude Opus 5.5](https://platform.claude.com/docs/en/models/opus-5-5/overview)

Fjord Glass is an independent community project.

## License

[MIT](LICENSE)
