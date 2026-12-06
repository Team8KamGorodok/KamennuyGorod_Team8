"""Prepare the local CPU recognizer and bundled Windows decoder."""
from pathlib import Path
import shutil

import gigaam
import imageio_ffmpeg

directory = Path(__file__).resolve().parents[1] / "models" / "GigaAM-v4-RNNT"
for name in ("v4_rnnt", "vad"):
    gigaam.load_model(name, device="cpu", fp16_encoder=False, download_root=str(directory))
shutil.copyfile(imageio_ffmpeg.get_ffmpeg_exe(), directory / "ffmpeg.exe")
