"""Local English and Russian wake word and command recognition using the default microphone."""
import json
import os
import queue
import re
import sys
import time
from pathlib import Path

import sounddevice as sd
import vosk

RU = os.getenv("RARITY_VOICE_LANGUAGE") == "ru-RU"
WAKE_WORD = "джарвис" if RU else "jarvis"
WAKE_WORDS = ("jarvis", "рэрити", "джарвис", "джервис", "джар вис", "джар виз", "рарити", "rarity")
WAKE = re.compile(r"^(?:(?:hey|okay)\s+)?(?:jarvis|джарвис|джервис|джар\s+ви[сз]|рарити|рэрити|rarity)\b[\s,.:!?—-]*", re.I)
CURSOR_TARGET = re.compile(
    r"^(?:(?:пожалуйста|давай|можешь)\s+)*(?:перенеси|перенести|перемести|переместить|переведи|"
    r"перевести|перетащи|наведи|поставь|передвинь)\s+(?:(?:мой|мою|е[её])\s+)?"
    r"(?:курсор|указатель|мышь|мышку)\s+(?:пожалуйста\s+)?(?:на\s+|к\s+|нас\s+)(?P<target>.+)$", re.I)
DESKTOP_TARGET = re.compile(r"\s+на рабочем столе$", re.I)
APP_PRONUNCIATIONS = {
    "Spotify": ("спот и фай", "спот и фая", "с поти фай", "с поти фая", "спа ти фай",
                "с пути фай", "с пути фая", "спать фай"),
    "Telegram": ("телеграм", "телеграмм"),
    "Claude": ("клод", "клода"),
}
APP_GRAMMAR = ("джарвис", "на значок", "на иконку", "на приложение", "на", "к", "курсор",
               "перенеси курсор", "переведи курсор", "переместить курсор", "наведи курсор",
               "внизу экрана", "снизу экрана", "снизу экраном", "спот и файл", "файл",
               "на рабочем столе", "[unk]")


class ApplicationRecognizer:
    def __init__(self, model, rate):
        pronunciations = [phrase for phrases in APP_PRONUNCIATIONS.values() for phrase in phrases]
        vocabulary = [phrase for phrase in (*APP_GRAMMAR, *pronunciations)
                      if all(model.vosk_model_find_word(word) >= 0 for word in phrase.split()) or phrase == "[unk]"]
        self.decoder = vosk.KaldiRecognizer(model, rate, json.dumps(vocabulary, ensure_ascii=False))

    def normalize_cursor_command(self, command, audio):
        match = CURSOR_TARGET.match(command)
        if not match or len(match["target"].split()) > 9 or not audio:
            return command
        # A regular file is an allowed visual target and must not become an app.
        if re.search(r"\bфайл(?:а|у|ом|е)?\b", match["target"], re.I):
            return command
        self.decoder.AcceptWaveform(bytes(audio))
        target = json.loads(self.decoder.FinalResult()).get("text", "")
        self.decoder.Reset()
        names = {name for name, phrases in APP_PRONUNCIATIONS.items()
                 if any(f" {phrase} " in f" {target} " for phrase in phrases)}
        if len(names) != 1:
            return command
        app = names.pop()
        suffix = DESKTOP_TARGET.search(command)
        return f"перемести курсор на {app}" + (suffix[0] if suffix else "")


def emit(**event):
    print(json.dumps(event), flush=True)


def bind_to_parent():
    """Keep the microphone worker alive only while its Rarity process exists."""
    parent = os.getenv("RARITY_VOICE_PARENT")
    if os.name != "nt" or not parent:
        return
    import ctypes
    from ctypes import wintypes
    from threading import Thread

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.CloseHandle.restype = wintypes.BOOL
    handle = kernel.OpenProcess(0x00100000, False, int(parent))  # SYNCHRONIZE
    if not handle:
        sys.exit(0)

    def wait():
        result = kernel.WaitForSingleObject(handle, 0xFFFFFFFF)
        kernel.CloseHandle(handle)
        os._exit(0 if result == 0 else 1)

    Thread(target=wait, daemon=True).start()


def listen():
    vosk.SetLogLevel(-1)
    folder = "vosk-model-small-ru-0.22" if RU else "vosk-model-small-en-us-0.15"
    model_path = Path(os.environ.get("RARITY_VOSK_MODEL") or Path(os.environ["LOCALAPPDATA"]) / "RarityVoice" / folder)
    if not (model_path / "am" / "final.mdl").is_file():
        raise FileNotFoundError(("Укажи папку модели Vosk в настройках микрофона. " if RU else
                                 "Select an extracted Vosk model folder in voice settings. Expected ") + str(model_path))
    model = vosk.Model(str(model_path))
    rate = int(sd.query_devices(kind="input")["default_samplerate"])
    recognize(model, rate)


def recognize(model, rate, recording=None):
    decoder = vosk.KaldiRecognizer(model, rate)
    wake_vocabulary = [word for word in WAKE_WORDS
                       if not hasattr(model, "vosk_model_find_word") or all(model.vosk_model_find_word(w) >= 0 for w in word.split())]
    if not wake_vocabulary:
        wake_vocabulary = [WAKE_WORD]
    name_decoder = vosk.KaldiRecognizer(model, rate, json.dumps([*wake_vocabulary, "[unk]"], ensure_ascii=False))
    apps = ApplicationRecognizer(model, rate) if hasattr(model, "vosk_model_find_word") and model.vosk_model_find_word("джарвис") >= 0 else None
    phrase_audio = bytearray()
    max_phrase_bytes = rate * 2 * 18
    samples = queue.Queue(maxsize=32)

    def capture(data, frames, timing, status):
        try:
            samples.put_nowait((time.monotonic(), bytes(data), bool(status)))
        except queue.Full:
            pass

    deadline = 0
    heard_followup = False
    wake_announced = False
    def chunks():
        if recording is not None:
            emit(state="ready")
            now = time.monotonic()
            for block in recording:
                now += len(block) / (rate * 2)
                yield now, block, False
            return
        with sd.RawInputStream(samplerate=rate, channels=1, dtype="int16",
                               blocksize=rate // 10, callback=capture):
            emit(state="ready")
            while True:
                yield samples.get(timeout=5)

    previous = time.monotonic()
    for now, audio, overflow in chunks():
        if overflow or now - previous > 0.5:
            decoder.Reset()
            name_decoder.Reset()
            phrase_audio.clear()
            deadline = 0
            heard_followup = False
            wake_announced = False
        previous = now
        phrase_audio.extend(audio)
        if len(phrase_audio) > max_phrase_bytes:
            del phrase_audio[:-max_phrase_bytes]
        final = decoder.AcceptWaveform(audio)
        name_decoder.AcceptWaveform(audio)
        if not final:
            partial = json.loads(decoder.PartialResult()).get("partial")
            # Vosk produces partial hypotheses while the user is still
            # speaking. Fire the acknowledgement as soon as the leading
            # wake word is stable; do not wait for the utterance endpoint.
            if not wake_announced and partial and WAKE.match(partial.strip()):
                emit(state="awake")
                wake_announced = True
            if deadline and partial and now <= deadline:
                heard_followup = True
            if deadline and (now > deadline + 20 or now > deadline and not heard_followup):
                deadline = 0
                heard_followup = False
                emit(state="ready")
            continue
        text = json.loads(decoder.Result()).get("text", "").strip()
        completed_audio = phrase_audio
        phrase_audio = bytearray()
        name_only = json.loads(name_decoder.FinalResult()).get("text", "").strip().casefold() in {
            word.casefold() for word in wake_vocabulary
        }
        name_decoder.Reset()
        if not deadline and name_only and len(text.split()) <= 1:
            text = WAKE_WORD
        if not text:
            wake_announced = False
            continue
        wake = WAKE.match(text)
        if wake_announced and not wake and not deadline:
            # Occasionally the full decoder drops a word that was already
            # recognized in its partial result; keep the following command.
            text = WAKE_WORD + " " + text
            wake = WAKE.match(text)
        if wake:
            text = text[wake.end():].strip()
            if not wake_announced:
                emit(state="awake")
            if not text:
                deadline = now + 6
                heard_followup = False
                wake_announced = False
                continue
        elif not deadline or (now > deadline and not heard_followup):
            wake_announced = False
            continue
        deadline = 0
        heard_followup = False
        wake_announced = False
        if apps is not None:
            text = apps.normalize_cursor_command(text, completed_audio)
        emit(command=text)
        emit(state="ready")


if __name__ == "__main__":
    try:
        bind_to_parent()
        listen()
    except Exception as exc:
        emit(error=str(exc) or type(exc).__name__)
        sys.exit(1)
