# Stenor

[![As seen on Open Source Alternatives](https://www.opensourcealternatives.to/badge-osa.svg)](https://www.opensourcealternatives.to)

**Write with your voice — in any application.**

Hold a key, speak, release — and the text appears where your cursor is: in Word, the browser,
VS Code, Slack or Teams. Stenor transcribes your speech with Google Gemini.

Website: [www.stenor.app](https://www.stenor.app)

## Features

- **Works everywhere** — whichever text field has focus is where the text lands.
- **Georgian and 96 more languages** — detected automatically, mixed speech included.
- **Lightweight** — lives in the system tray and is ready the moment you press the key.
- **Your data stays with you** — audio goes only to Google Gemini, using your own API key;
  Stenor stores neither the audio nor the text, and never logs the key.

All you need is a free Gemini API key: <https://aistudio.google.com/apikey>.

## Installation

Download one installer from the [latest release](https://github.com/giorgi02/Stenor/releases/latest):

- `Stenor-win-lite-Setup.exe` — small (~19 MB). Needs the
  [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) and offers
  to download it if it is missing.
- `Stenor-win-Setup.exe` — self-contained, nothing else needed (~317 MB installed).

The installer is unsigned, so SmartScreen may warn you — click **More info → Run anyway**.
Updates download in the background and install on the next launch. Uninstall via
**Settings → Apps → Stenor**.

## Usage

On first launch a setup wizard checks the API key, microphone and hotkey, then lets you try a
dictation. Run it again any time from the tray menu (*Set up & test…*).

Then, in any text field: **hold Right Ctrl**, speak, release — the text appears within seconds.

Settings (double-click the tray icon): API key, spoken languages, hotkey (any key or
combination), Hold / Toggle mode, start with Windows, and an experimental **Live typing** mode
that types sentence by sentence while you speak (on Gemini 3.1 Flash Live by default, or the
experimental Gemini Transcribe Live 1).

## Known limitations

- In elevated (administrator) windows the text cannot be inserted directly — it stays on the
  clipboard for a manual Ctrl+V. Run Stenor as administrator to avoid this.
- Hotkeys that include the **Win** key may still trigger the Windows shortcut.
- In Live typing mode, switching windows mid-dictation sends the remaining text to the newly
  focused field.

## For developers

C# / .NET 10 + WPF. Build instructions and architecture: [CLAUDE.md](CLAUDE.md); release
process: [docs/release.md](docs/release.md). Regression checks:
`dotnet run --project tests/Stenor.RegressionTests -c Release`.

## License

[MIT](LICENSE)
