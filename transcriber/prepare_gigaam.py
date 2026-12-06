from pathlib import Path
import shutil

from gigaam_loader import load_model
import imageio_ffmpeg

directory = Path(__file__).resolve().parents[1] / "models" / "GigaAM-v4-RNNT"
for name in ("v4_rnnt", "vad"):
    load_model(name, download_root=str(directory))
shutil.copyfile(imageio_ffmpeg.get_ffmpeg_exe(), directory / "ffmpeg.exe")
