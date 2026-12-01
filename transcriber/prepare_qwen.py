"""Prepare the exact GGUF consumed by QwenServer on developer machines."""
import hashlib
from pathlib import Path

from huggingface_hub import hf_hub_download

MODEL = "Qwen3-14B-Q4_K_M.gguf"
SHA256 = "500a8806e85ee9c83f3ae08420295592451379b4f8cf2d0f41c15dffeb6b81f0"
DIRECTORY = Path(__file__).resolve().parents[1] / "analysis" / "models"


def valid(path):
    if not path.is_file() or path.stat().st_size != 9001752960:
        return False
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(8 * 1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest() == SHA256


if __name__ == "__main__":
    target = DIRECTORY / MODEL
    if not valid(target):
        print(f"Downloading {MODEL} (9 GB)...", flush=True)
        hf_hub_download("Qwen/Qwen3-14B-GGUF", MODEL, local_dir=DIRECTORY,
                        force_download=target.exists())
        if not valid(target):
            raise SystemExit(f"Invalid GGUF checksum: {target}")
    print(f"Verified {MODEL}")
