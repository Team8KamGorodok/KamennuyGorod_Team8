import hashlib
from pathlib import Path

from huggingface_hub import hf_hub_download

REPO_ID = "Qwen/Qwen2.5-3B-Instruct-GGUF"
DIRECTORY = Path(__file__).resolve().parents[1] / "analysis" / "models"
SHARDS = {"qwen2.5-3b-instruct-q4_k_m.gguf": "626b4a6678b86442240e33df819e00132d3ba7dddfe1cdc4fbb18e0a9615c62d"}


SHARDS.update({
    f"qwen2.5-14b-instruct-q4_k_m-{i:05}-of-00003.gguf": digest
    for i, digest in enumerate((
        "a09ea5e7b1eafb1b30b241726c3cc3c905c96f14ad41e246ffa5f44e53904f68",
        "21b9457d079680d284e90ef69607c4b2d8ef64a09d4729cb7b5e1357bdba41ae",
        "c8d37006760a387a35216e070e6664d7da927f10be8eb870fef2e3d4833d9976",
    ), 1)
})


def valid(path: Path, expected_sha256: str) -> bool:
    if not path.is_file():
        return False
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(8 * 1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest() == expected_sha256


if __name__ == "__main__":
    DIRECTORY.mkdir(parents=True, exist_ok=True)

    for filename, expected_sha256 in SHARDS.items():
        target = DIRECTORY / filename
        if not valid(target, expected_sha256):
            print(f"Downloading {filename}...", flush=True)
            hf_hub_download(
                repo_id=REPO_ID.replace("3B", "14B") if "-14b-" in filename else REPO_ID,
                filename=filename,
                local_dir=DIRECTORY,
                force_download=target.exists(),
            )
            if not valid(target, expected_sha256):
                raise SystemExit(f"Invalid GGUF checksum: {target}")
        print(f"Verified {filename}")
