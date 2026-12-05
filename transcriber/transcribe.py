import argparse
import json
import os
import subprocess
import sys
import tempfile
import time
import traceback
import uuid
import wave
from pathlib import Path


def emit(event, **data):
    print(json.dumps(dict(event=event, **data), ensure_ascii=False), flush=True)


def timestamp(seconds):
    minutes, seconds = divmod(int(seconds), 60)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{seconds:02}"


def recognize(model, directory, source, output):
    started = time.monotonic()
    with tempfile.TemporaryDirectory() as work:
        wav = Path(work) / "call.wav"
        subprocess.run([str(directory / "ffmpeg.exe"), "-nostdin", "-v", "error", "-i", str(source),
                        "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", str(wav)],
                       check=True, stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
        with wave.open(str(wav)) as audio:
            duration = audio.getnframes() / audio.getframerate()
        result = model.transcribe_longform(str(wav), vad_model_path=str(directory / "vad.ckpt"),
                                           fr_batch_size=2)
        segments = [dict(start=round(s.start, 2), end=round(s.end, 2), text=s.text.strip())
                    for s in result["e2e"].segments if s.text.strip()]

    stem = f"{source.stem}-{uuid.uuid4().hex[:12]}"
    json_path, txt_path = output / (stem + ".json"), output / (stem + ".txt")
    elapsed = round(time.monotonic() - started, 2)
    record = dict(source=str(source), model=directory.name, device="cpu", duration=duration,
                  processing_seconds=elapsed, segments=segments)
    txt_path.write_text("\n".join(f"[{timestamp(s['start'])} – {timestamp(s['end'])}] {s['text']}"
                                  for s in segments), encoding="utf-8")
    json_path.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
    emit("file_done", file=str(source), json=str(json_path), txt=str(txt_path), duration=duration,
         processing=elapsed, segments=len(segments))


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--model", required=True, type=Path)
    parser.add_argument("--output-dir", required=True, type=Path)
    parser.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args()
    directory = args.model.resolve()
    os.environ["PATH"] = str(directory) + os.pathsep + os.environ.get("PATH", "")
    started = time.monotonic()
    try:
        import gigaam
        model = gigaam.load_model(str(directory / "v4_rnnt.ckpt"), device="cpu", fp16_encoder=False)
        emit("model_loaded", model=directory.name, device="cpu", seconds=time.monotonic()-started)
    except Exception as exc:
        traceback.print_exc(file=sys.stderr)
        emit("model_error", error=str(exc))
        return 1
    args.output_dir.mkdir(parents=True, exist_ok=True)
    failed = 0
    for source in args.files:
        emit("file_started", file=str(source))
        try:
            recognize(model, directory, source, args.output_dir)
        except Exception as exc:
            failed += 1
            traceback.print_exc(file=sys.stderr)
            emit("file_error", file=str(source), error=str(exc))
    emit("batch_done", total=len(args.files), ok=len(args.files)-failed,
         failed=failed, seconds=time.monotonic()-started)
    return 0


if __name__ == "__main__":
    sys.exit(main())
