<p align="center">
  <img src="docs/assets/rarity-cursor.gif" alt="Rarity reacting to the mouse pointer" width="356">
</p>

# Rarity Desktop Companion

An animated companion for Windows that walks across your desktop, follows your pointer with her eyes, and helps with everyday tasks by voice or text.

**[Download Portable](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-v2-Windows-x64-Portable.zip)** · **[Download Lite](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-v2-Windows-x64-Lite.zip)** · [Command reference](docs/COMMANDS.md) · [Russian guide](docs/PROJECT_GUIDE_RU.md)

> **Source vs. v2** — The latest source adds more English commands and language-aware microphone setup. The v2 downloads below are unchanged. Portable v2 bundles Russian speech recognition only. Build from source for the English voice instructions below.

## Download for Windows x64

Choose **one** app ZIP from [release v2](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/tag/v2). Extract the entire archive into a new folder before running it.

| | [Portable · 232 MB](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-v2-Windows-x64-Portable.zip) | [Lite · 84 MB](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-v2-Windows-x64-Lite.zip) |
|---|---|---|
| Best for | First-time setup and microphone input | A smaller download or an existing Python setup |
| .NET 10 Desktop Runtime | Included | [Install the x64 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) |
| Python, speech libraries and Russian Vosk model | Included | Optional, install separately for voice input |
| Launch | `Start Rarity.cmd` to use the bundled microphone setup | `Rarity Desktop Companion.exe` |

Both editions have the same desktop features. **Voice input** turns your speech into text. **Voice output** reads Rarity’s replies aloud. Neither app ZIP includes a chat model, speech synthesis weights, or API credentials.

**Optional voice output for either edition** · [Download CosyVoice 3 Setup · 478 MB](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-CosyVoice3-Windows-x64-Setup.zip) · [Installation instructions](#local-speech-with-cosyvoice-3)

## First launch

1. Right-click Rarity or her tray icon to open AI and voice settings. Double-click Rarity to type a quick message. You can show the reply above her without opening the full chat.
2. Choose a chat provider. For **API**, enter your provider’s OpenAI-compatible base URL, key, and model ID. For **Local**, start a compatible server such as LM Studio, load a model, and enter its endpoint and model ID.
3. Choose **Cloud** for ElevenLabs or **Local** for CosyVoice. Use **Play test phrase** to check speech output. You can also keep replies text-only.
4. Enable only the desktop tools you want. Choose the folders Rarity may use and review the separate permissions for API tools and screenshots.

**For faster replies on lower-end PCs**, I recommend a hosted chat model and ElevenLabs. This keeps both inference workloads off your PC. Cloud providers may charge for usage and receive the data needed for each request.

## Try a command

Double-click Rarity to type, or say “Jarvis” followed by a command with the English voice model.

### Move the cursor

**“Move the cursor to the center of the screen.”** Rarity moves the pointer for you. Enable pointer control in settings first.

![Rarity moving the mouse pointer across the desktop](docs/assets/rarity-walk.gif)

### Go to the cursor

**“Go to the cursor.”** Rarity walks to the pointer while the pointer stays in place. Say **“Stop walking”** to interrupt her.

<!-- Add the walking demo here when available. -->

Try **Smile**, **Open Notepad**, or **Play Me at the zoo on YouTube**. See the [command reference](docs/COMMANDS.md) for examples, permissions, and cancellation.

## Features and permissions

| Feature | How it works |
|---|---|
| Quick commands | Common commands run through local rules without calling the chat model. Web search and playback still need internet access. |
| Voice and chat | Say “Rarity” or “Jarvis” with the English microphone model. Use saved conversations, recall across chats, or the quick prompt. |
| Web and music | Search the web, open a tab, find a YouTube video by title or URL, pause, resume, skip tracks, check what’s playing, and adjust volume. YouTube uses Microsoft Edge. If autoplay is blocked, press Play. |
| Windows and pointer | Open or switch supported apps, minimize windows, request a normal close, move the pointer, scroll, type, or drag within a specified window. |
| Screen assistance | Preview a window or monitor locally. With screenshot sharing enabled, a compatible vision model can request an image during a conversation. A full monitor capture can include other visible apps. |
| Files | List and search allowed folders, read text, create or edit a file, copy, rename, and move files. Transfers reject occupied destinations. Deletion requires confirmation and uses the Recycle Bin. |
| Character controls | Ask Rarity to walk to a screen position, stop, change expression, or play an available animation. |
| Show over games | Enable a click-through overlay for windowed or borderless games. Use the tray icon to turn it off. If Rarity disappears in exclusive fullscreen, switch to borderless mode. |

Try typing `Open a tab https://example.org`, `Play https://youtu.be/jNQXAC9IVRw`, or `Copy file "notes.txt" to "notes-backup.txt"` in an allowed folder.

## Local speech with CosyVoice 3

The [optional setup ZIP](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases/download/v2/Rarity-CosyVoice3-Windows-x64-Setup.zip) contains the Python runtime, inference code, worker, and a starter profile. **Setup downloads about 7.85 GB** of PyTorch and [Fun-CosyVoice3-0.5B weights](https://huggingface.co/FunAudioLLM/Fun-CosyVoice3-0.5B-2512) on first use and verifies SHA-256 checksums. Allow 15 GB of free space on NTFS or 25 GB on exFAT. A compatible NVIDIA GPU is recommended.

1. Extract the voice ZIP separately, preferably to a short writable path like `D:\RarityVoice`.
2. Run `Setup CosyVoice.cmd` and wait for **Ready**. Run it again to resume an interrupted download.
3. In Rarity, choose **Local** speech synthesis. Set **CosyVoice folder** to the directory containing `Python310` and `rarity-voice.json`. Leave RVC disabled for the first test.
4. Click **Play test phrase**. After setup, local speech synthesis can work offline.

The first synthesis can take longer while the model loads. The starter voice uses the [upstream CosyVoice demo](https://github.com/FunAudioLLM/CosyVoice). To use your own voice, place a clean WAV you have permission to use in the voice folder. In `rarity-voice.json`, set `reference` to the WAV filename and `transcript` to the words spoken in it. Save as UTF-8 and restart Rarity.

## English and Russian voice input

New profiles start in **English (US)**. Choose **English (US)** or **Russian** in the appearance settings. Existing profiles keep their saved language. The current source uses this choice for the default recognition model and reply language. A custom model path overrides automatic selection.

1. Download [US English](https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip) or [Russian](https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip). Extract the model folder into `%LOCALAPPDATA%\RarityVoice` or select the extracted folder in voice input settings.
2. Select your Python executable. Turn the microphone off and back on after changes.
3. Say “Jarvis, go to the cursor” or “Rarity, open Notepad” with the matching model. Both Rarity and Jarvis work as wake words.

### Python for Lite and source builds

From the extracted app directory, install the speech packages into the Python environment you plan to use.

```powershell
python -m pip install -r Voice/requirements-stt.txt
```

For a source checkout, run the command from `Rarity.Desktop`. For Portable v2 with Russian input, use `Start Rarity.cmd`.

## Build from source

Use Windows and the .NET 10 SDK.

```powershell
dotnet restore Rarity.sln
dotnet run --project Rarity.Desktop/Rarity.Desktop.csproj
```

For a framework-dependent Windows x64 build, run

```powershell
dotnet publish Rarity.Desktop/Rarity.Desktop.csproj -c Release -r win-x64 --self-contained false -p:PlaywrightPlatform=win -o release/win-x64
```

`Rarity.Core` contains command contracts, movement and animation logic. `Rarity.Desktop` contains the WPF app, voice workers, settings, and Windows integrations. Character assets live in `public/assets/characters` and tool skills in `.opencode/skills`.

[Detailed project guide in Russian](docs/PROJECT_GUIDE_RU.md) · [All releases](https://github.com/CHEBUPELKA777228/rarity-desktop-companion/releases)
