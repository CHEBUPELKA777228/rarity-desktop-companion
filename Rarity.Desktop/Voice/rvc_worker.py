import json
import os
import sys
import traceback
import types
from pathlib import Path


PROTOCOL_OUT = sys.stdout
PREFIX = "RARITY_RVC "


def reply(**data):
    PROTOCOL_OUT.write(PREFIX + json.dumps(data, ensure_ascii=True) + "\n")
    PROTOCOL_OUT.flush()


def main():
    root = Path(sys.argv[1]).resolve()
    model_path = Path(sys.argv[2]).resolve()
    index_path = Path(sys.argv[3]).resolve()
    index_rate = float(sys.argv[4])
    sys.path.insert(0, str(root / "pydeps"))
    sys.path.insert(0, str(root))
    os.environ["weight_root"] = str(model_path.parent)
    os.environ["index_root"] = str(index_path.parent)
    os.environ["outside_index_root"] = str(index_path.parent)
    os.environ["rmvpe_root"] = str(root / "assets" / "rmvpe")

    # Keep model and library chatter off the line-oriented IPC channel.
    sys.stdout = sys.stderr
    sys.argv = [sys.argv[0]]

    # CosyVoice's Python runtime also has a top-level `configs` package. Point
    # that import explicitly at RVC to avoid loading CosyVoice's configuration.
    rvc_configs = types.ModuleType("configs")
    rvc_configs.__path__ = [str(root / "configs")]
    rvc_configs.__package__ = "configs"
    sys.modules["configs"] = rvc_configs

    import torch
    import soundfile as sf
    from infer.cli import create_config
    from infer.vc.modules import VC

    torch.set_num_threads(2)
    config = create_config()
    converter = VC(config)
    converter.get_vc(model_path.name)
    reply(ready=True)

    for raw in sys.stdin:
        try:
            request = json.loads(raw)
            status, result = converter.vc_single(
                0,
                request["input"],
                0,
                "rmvpe",
                str(index_path),
                index_rate,
                0,
                1.0,
                0.33,
            )
            if not result or result[0] is None or result[1] is None:
                raise RuntimeError(status)
            sample_rate, audio = result
            sf.write(request["output"], audio, sample_rate, subtype="PCM_16")
            if not Path(request["output"]).is_file() or Path(request["output"]).stat().st_size == 0:
                raise RuntimeError("RVC produced an empty file")
            reply(ok=True)
        except Exception as error:
            reply(error=str(error))


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        reply(error=str(error), traceback=traceback.format_exc())
        raise
