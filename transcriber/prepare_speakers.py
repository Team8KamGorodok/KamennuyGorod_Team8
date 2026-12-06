"""Install offline diarization assets alongside GigaAM."""
from pathlib import Path
import shutil
import tarfile
import tempfile
import urllib.request

ROOT = "https://github.com/k2-fsa/sherpa-onnx/releases/download/"
DIRECTORY = Path(__file__).resolve().parents[1] / "models" / "GigaAM-v4-RNNT"
EMBEDDING = "3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx"


def prepare():
    DIRECTORY.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=DIRECTORY) as folder:
        tmp = Path(folder)
        if not (DIRECTORY / "speaker-segmentation.onnx").is_file():
            archive = tmp / "model.tar.bz2"
            urllib.request.urlretrieve(ROOT + "speaker-segmentation-models/sherpa-onnx-pyannote-segmentation-3-0.tar.bz2", archive)
            with tarfile.open(archive) as tar:
                member = next(m for m in tar if m.isfile() and Path(m.name).name == "model.onnx")
                with tar.extractfile(member) as src, (tmp / "seg.onnx").open("wb") as dst:
                    shutil.copyfileobj(src, dst)
            (tmp / "seg.onnx").replace(DIRECTORY / "speaker-segmentation.onnx")
        if not (DIRECTORY / "speaker-embedding.onnx").is_file():
            urllib.request.urlretrieve(ROOT + "speaker-recongition-models/" + EMBEDDING, tmp / "emb.onnx")
            (tmp / "emb.onnx").replace(DIRECTORY / "speaker-embedding.onnx")


if __name__ == "__main__":
    prepare()
