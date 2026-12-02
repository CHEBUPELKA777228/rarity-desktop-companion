"""Local Russian wake word and command recognition using the default microphone."""
import json
import os
import queue
import re
import sys
import time
from pathlib import Path

import sounddevice as sd
import vosk

WAKE = re.compile(r"^(?:рарити|рэрити|рерити|рэритти|раритти|рэрити́)\b[\s,.:!?—-]*", re.I)


def emit(**event):
    print(json.dumps(event), flush=True)


def listen():
    vosk.SetLogLevel(-1)
    model_path = os.environ.get("RARITY_VOSK_MODEL") or str(Path(os.environ["LOCALAPPDATA"]) / "RarityVoice" / "vosk-model-small-ru-0.22")
    model = vosk.Model(model_path)
    rate = int(sd.query_devices(kind="input")["default_samplerate"])
    decoder = vosk.KaldiRecognizer(model, rate)
    name_decoder = vosk.KaldiRecognizer(model, rate, json.dumps(["рэрити", "[unk]"], ensure_ascii=False))
    samples = queue.Queue(maxsize=32)

    def capture(data, frames, timing, status):
        try:
            samples.put_nowait((time.monotonic(), bytes(data), bool(status)))
        except queue.Full:
            pass

    deadline = 0
    heard_followup = False
    with sd.RawInputStream(samplerate=rate, channels=1, dtype="int16",
                           blocksize=rate // 10, callback=capture):
        emit(state="ready")
        previous = time.monotonic()
        while True:
            now, audio, overflow = samples.get(timeout=5)
            if overflow or now - previous > 0.5:
                decoder.Reset()
                name_decoder.Reset()
                deadline = 0
                heard_followup = False
            previous = now
            final = decoder.AcceptWaveform(audio)
            name_decoder.AcceptWaveform(audio)
            if not final:
                partial = json.loads(decoder.PartialResult()).get("partial")
                if deadline and partial and now <= deadline:
                    heard_followup = True
                if deadline and (now > deadline + 20 or now > deadline and not heard_followup):
                    deadline = 0
                    heard_followup = False
                    emit(state="ready")
                continue
            text = json.loads(decoder.Result()).get("text", "").strip()
            name_only = json.loads(name_decoder.FinalResult()).get("text") == "рэрити"
            name_decoder.Reset()
            if not deadline and name_only and len(text.split()) <= 1:
                text = "рэрити"
            if not text:
                continue
            wake = WAKE.match(text)
            if wake:
                text = text[wake.end():].strip()
                if not text:
                    deadline = now + 6
                    heard_followup = False
                    emit(state="awake")
                    continue
            elif not deadline or (now > deadline and not heard_followup):
                continue
            deadline = 0
            heard_followup = False
            emit(command=text)
            emit(state="ready")


if __name__ == "__main__":
    try:
        listen()
    except Exception as exc:
        emit(error=str(exc) or type(exc).__name__)
        sys.exit(1)
