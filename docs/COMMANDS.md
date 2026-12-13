# Commands for Rarity

[Setup and downloads](../README.md) · [Russian guide](PROJECT_GUIDE_RU.md) · Current source, including commands added after v2

Double-click Rarity to type a command. With voice input enabled, start with **Rarity** or **Jarvis**. Choose a matching Vosk model. For exact paths and numbers, typing is more reliable.

## Commands handled by local rules

The examples below select a tool without asking a chat model to interpret the command. This still requires the relevant permission and a valid target. Search, streaming, and cloud voice output use the internet.

### Movement, expressions, and chat

Rarity moves independently of the mouse pointer. Use an animation available for the active character.

- `go to the cursor`
- `go to the top left corner`
- `walk to the center of the screen`
- `stop walking`
- `smile`
- `look worried`
- `play animation tilt`
- `what time is it?`
- `open chat`
- `what are you doing?`

### Search, tabs, and playback

Search returns a short result from one source. YouTube search opens results. A playback request tries to start a video in Edge. If autoplay is blocked, press Play in the player. Track metadata and skipping depend on the active media session.

- `Google Rarity WPF`
- `look up Rarity WPF`
- `play Me at the zoo on YouTube`
- `find sunsets on YouTube`
- `pause the video`
- `next video`
- `resume video`
- `previous video`
- `open a tab https://example.org`
- `play Toxic by Britney Spears on Spotify`
- `turn the music off`
- `resume music`
- `what's playing?`
- `what is the volume`

### Windows, pointer, and local screenshots

Use one unambiguous window title. Window-relative pointer and drag positions use a 0–1000 scale along each axis. Screen clicks use pixel coordinates. Use a blank Notepad window for text input. Press Esc to interrupt a drag. A normal close can trigger a save prompt. A screenshot preview opens locally.

- `move the cursor to the center of the screen`
- `click at 300, 400`
- `scroll down`
- `open Notepad`
- `list open windows`
- `minimize window Notepad`
- `switch to Notepad`
- `close window Notepad`
- `screenshot monitor 1`
- `screenshot window Paint`
- `observe window Paint`
- `scroll window Paint down`
- `move in window Paint to 400,200`
- `drag in window Paint from 100,200 to 500,600`
- `type in window Notepad: Hello`

### Files

Select an allowed folder first. Quote paths and use a unique filename. Opening a text file reads it into chat. Editing can replace the whole file, while replace targets matching text. Review the destination and any confirmation prompt. Copy and move reject occupied destinations. Deletion requires confirmation and uses the Recycle Bin.

- `create a file "notes.txt" with text hello`
- `list files`
- `open file "notes.txt"`
- `read file "notes.txt"`
- `edit file "notes.txt": hello`
- `append to file "notes.txt": done`
- `replace in file "notes.txt" "old" with "new"`
- `copy file "notes.txt" to "copy.txt"`
- `rename file "notes.txt" to "new.txt"`
- `move file "notes.txt" to "drafts/notes.txt"`
- `delete file "notes.txt"`
- `find files "*.txt" in folder "notes"`
- `find text "hello" in folder "notes"`

## Canceling a request

Use `cancel` or `no, wait`. A stop request can prevent remaining steps. It cannot undo completed actions. Use `stop walking` to stop movement specifically.

## When the model is involved

Conversation, reasoning over a screenshot, and requests outside the local patterns may use the configured Local or API model. The model can propose a limited sequence of tools. The app checks permissions and targets before acting. A refusal or cancellation ends the attempt. If a target is ambiguous, specify one window or file.

Windows and file access for an API endpoint and permission to send screenshots are separate settings. With sharing enabled, a vision request may include everything visible on the selected monitor. Prefer a single window and check its contents first. Keep sensitive data out of shared folders and screenshots.
