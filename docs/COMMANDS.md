# Commands for Rarity

[Setup and downloads](../README.md) · Current source, including commands added after v2

Double-click Rarity to type a command. With voice input enabled, start with **Rarity** or **Jarvis** in English, or **Рарити** or **Джарвис** in Russian. Choose a matching Vosk model. For exact paths and numbers, typing is more reliable.

## Commands handled by local rules

The examples below select a tool without asking a chat model to interpret the command. This still requires the relevant permission and a valid target. Search, streaming, and cloud voice output use the internet. A dash means only an English example is shown. Examples in the two columns can use different targets.

### Movement, expressions, and chat

Rarity moves independently of the mouse pointer. Use an animation available for the active character.

| English (US) | Русский |
|---|---|
| `go to the cursor` | `Иди к курсору` |
| `go to the top left corner` | — |
| `walk to the center of the screen` | `Подойди к центру экрана` |
| `stop walking` | `Остановись` |
| `smile` | `Улыбнись` |
| `look worried` | — |
| `play animation tilt` | `Покажи анимацию tilt` |
| `what time is it?` | `Который час?` |
| `open chat` | `Открой чат` |
| `what are you doing?` | `Что ты делаешь?` |

### Search, tabs, and playback

Search returns a short result from one source. YouTube search opens results. A playback request tries to start a video in Edge. If autoplay is blocked, press Play in the player. Track metadata and skipping depend on the active media session.

| English (US) | Русский |
|---|---|
| `Google Rarity WPF` | `Погугли Rarity WPF` |
| `look up Rarity WPF` | — |
| `play Me at the zoo on YouTube` | `Включи Me at the zoo на YouTube` |
| `find sunsets on YouTube` | `Найди на ютубе космос` |
| `pause the video` | `Поставь видео на паузу` |
| `next video` | `Следующее видео` |
| `resume video` | `Продолжи видео` |
| `previous video` | `Предыдущее видео` |
| `open a tab https://example.org` | `Открой вкладку https://example.org` |
| `play Toxic by Britney Spears on Spotify` | `Включи трек Toxic исполнитель Britney Spears` |
| `turn the music off` | `Приостанови музыку` |
| `resume music` | `Включи музыку` |
| `what's playing?` | `Что сейчас играет?` |
| `what is the volume` | `Какая сейчас громкость` |

### Windows, pointer, and local screenshots

Use one unambiguous window title. Window-relative pointer and drag positions use a 0–1000 scale along each axis. Screen clicks use pixel coordinates. Use a blank Notepad window for text input. Press Esc to interrupt a drag. A normal close can trigger a save prompt. A screenshot preview opens locally.

| English (US) | Русский |
|---|---|
| `move the cursor to the center of the screen` | `Наведи курсор в центр экрана` |
| `click at 300, 400` | `Кликни по точке 300, 400` |
| `scroll down` | — |
| `open Notepad` | `Открой блокнот` |
| `list open windows` | — |
| `minimize window Notepad` | `Сверни окно Блокнот` |
| `switch to Notepad` | `Покажи окно Блокнот` |
| `close window Notepad` | `Закрой окно Блокнот` |
| `screenshot monitor 1` | `Сделай скрин монитора №2` |
| `screenshot window Paint` | `Скриншот окна «Демонстрация»` |
| `observe window Paint` | `Состояние окна Paint` |
| `scroll window Paint down` | `Прокрути окно Paint вниз` |
| `move in window Paint to 400,200` | `Наведи в окне Paint 400,200` |
| `drag in window Paint from 100,200 to 500,600` | `Перетащи в окне Paint из 100,200 в 500,600` |
| `type in window Notepad: Hello` | `Введи в окне Notes: Hello` |

### Files

Select an allowed folder first. Quote paths and use a unique filename. Opening a text file reads it into chat. Editing can replace the whole file, while replace targets matching text. Review the destination and any confirmation prompt. Copy and move reject occupied destinations. Deletion requires confirmation and uses the Recycle Bin.

| English (US) | Русский |
|---|---|
| `create a file "notes.txt" with text hello` | `Создай файл «План.txt»` |
| `list files` | — |
| `open file "notes.txt"` | `Прочитай файл «notes.txt»` |
| `read file "notes.txt"` | — |
| `edit file "notes.txt": hello` | `Измени файл «План.txt»: новый текст` |
| `append to file "notes.txt": done` | — |
| `replace in file "notes.txt" "old" with "new"` | `Замени в файле «a.txt» «до» на «после»` |
| `copy file "notes.txt" to "copy.txt"` | `Скопируй файл «a.txt» в «b.txt»` |
| `rename file "notes.txt" to "new.txt"` | `Переименуй файл «a.txt» в «b.txt»` |
| `move file "notes.txt" to "drafts/notes.txt"` | `Перемести файл «a.txt» в «b.txt»` |
| `delete file "notes.txt"` | `Удали файл «План.txt»` |
| `find files "*.txt" in folder "notes"` | `Найди файлы «*.txt» в папке «notes»` |
| `find text "hello" in folder "notes"` | `Найди текст «hello» в папке «notes»` |

## Canceling a request

Use `cancel`, `no, wait`, `отмена`, or `нет, погоди`. A stop request can prevent remaining steps. It cannot undo completed actions. Use `stop walking` to stop movement specifically.

## When the model is involved

Conversation, reasoning over a screenshot, and requests outside the local patterns may use the configured Local or API model. The model can propose a limited sequence of tools. The app checks permissions and targets before acting. A refusal or cancellation ends the attempt. If a target is ambiguous, specify one window or file.

Windows and file access for an API endpoint and permission to send screenshots are separate settings. With sharing enabled, a vision request may include everything visible on the selected monitor. Prefer a single window and check its contents first. Keep sensitive data out of shared folders and screenshots.
