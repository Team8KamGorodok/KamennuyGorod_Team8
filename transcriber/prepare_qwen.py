"""Prepare the exact GGUF consumed by QwenServer on developer machines."""
import hashlib
from pathlib import Path

from huggingface_hub import hf_hub_download

REPO_ID = "Qwen/Qwen2.5-3B-Instruct-GGUF"
MODEL = "qwen2.5-3b-instruct-q4_k_m.gguf"
EXPECTED_SIZE = 2104932768
SHA256 = "626b4a6678b86442240e33df819e00132d3ba7dddfe1cdc4fbb18e0a9615c62d"
DIRECTORY = Path(__file__).resolve().parents[1] / "analysis" / "models"


def valid(path: Path) -> bool:
    if not path.is_file() or path.stat().st_size != EXPECTED_SIZE:
        return False
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(8 * 1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest() == SHA256


if __name__ == "__main__":
    DIRECTORY.mkdir(parents=True, exist_ok=True)
    target = DIRECTORY / MODEL
    if not valid(target):
        print(f"Downloading {MODEL} (2.1 GB)...", flush=True)
        hf_hub_download(
            repo_id=REPO_ID,
            filename=MODEL,
            local_dir=DIRECTORY,
            force_download=target.exists(),
        )
        if not valid(target):
            raise SystemExit(f"Invalid GGUF checksum: {target}")
    print(f"Verified {MODEL}")
