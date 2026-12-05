import json
import sys
import types
from pathlib import Path


def reply(**data):
    line = "RARITY_COSYVOICE " + json.dumps(data, ensure_ascii=True) + "\n"
    sys.stdout.buffer.write(line.encode("ascii"))
    sys.stdout.buffer.flush()


def main():
    root = Path(sys.argv[1])
    profile = json.loads((root / "rarity-voice.json").read_text(encoding="utf-8-sig"))
    repo = root / "repo"
    sys.path.insert(0, str(repo))
    sys.path.insert(0, str(repo / "third_party" / "Matcha-TTS"))
    # This profile uses raw text, as in the approved voice sample.
    # Skip optional normalizers that try to download resources at startup.
    sys.modules["ttsfrd"] = None
    sys.modules["wetext"] = None

    import soundfile as sf
    import torch

    # Inference needs audio utilities but none of Matcha's training imports.
    utils = types.ModuleType("matcha.utils")
    utils.__path__ = [str(repo / "third_party" / "Matcha-TTS" / "matcha" / "utils")]
    sys.modules["matcha.utils"] = utils
    import matcha
    matcha.utils = utils
    import matcha.utils.audio
    from cosyvoice.cli.cosyvoice import CosyVoice3

    model_path = root / "models" / profile["model"]
    reference = Path(profile["reference"])
    if not model_path.is_dir() or not reference.is_file():
        raise FileNotFoundError("Не найдена модель или WAV-референс CosyVoice.")
    prompt = "You are a helpful assistant.<|endofprompt|>" + profile["transcript"]
    model = CosyVoice3(str(model_path), fp16=torch.cuda.is_available())
    model.add_zero_shot_spk(prompt, str(reference), "rarity")
    reply(ready=True)

    for line in sys.stdin.buffer:
        try:
            request = json.loads(line.decode("utf-8"))
            chunks = model.inference_zero_shot(
                request["text"], prompt, str(reference), zero_shot_spk_id="rarity",
                stream=False, text_frontend=False,
            )
            samples = 0
            with sf.SoundFile(request["output"], mode="w", samplerate=model.sample_rate,
                              channels=1, subtype="PCM_16") as wav:
                for chunk in chunks:
                    audio = chunk["tts_speech"].squeeze(0).detach().float().cpu().numpy()
                    wav.write(audio)
                    samples += len(audio)
            if not samples:
                raise RuntimeError("CosyVoice не вернула аудио.")
            reply(ok=True)
        except Exception as error:
            reply(error=str(error))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        reply(error=str(error))
        sys.exit(1)
