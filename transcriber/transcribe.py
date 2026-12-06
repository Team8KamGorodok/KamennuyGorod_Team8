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

import numpy as np
import torch
try:
    import psutil
except ImportError:
    psutil = None
from gigaam_loader import load_model
from speakers import annotate, Diarizer


def emit(event, **data):
    print(json.dumps(dict(event=event, **data), ensure_ascii=False), flush=True)


def timestamp(seconds):
    minutes, seconds = divmod(int(seconds), 60)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{seconds:02}"


class Recognizer:
    def __init__(self, directory):
        self.path = str(directory / "v4_rnnt.ckpt")
        cores = psutil.cpu_count(logical=False) if psutil is not None else None
        cores = cores or os.cpu_count() or 1
        self.threads = min(cores, os.cpu_count() or cores, 8)
        torch.set_num_threads(self.threads)
        self.device = "cpu"
        if os.getenv("KAMGOROD_DEVICE", "auto").lower() != "cpu" and torch.cuda.is_available():
            try:
                if torch.cuda.mem_get_info()[0] >= 2 * 1024**3:
                    self.model = load_model(self.path, device="cuda")
                    self.device = "cuda"
                    return
            except (RuntimeError, OSError, ValueError) as exc:
                print(f"CUDA unavailable: {exc}", file=sys.stderr)
        self.use_cpu()

    def use_cpu(self):
        self.device = "cpu"
        self.model = load_model(self.path)

    @torch.inference_mode()
    def transcribe(self, wav, vad):
        # Keep the conservative CPU batch size when memory data is unavailable.
        free = psutil.virtual_memory().available / 1024**3 if psutil is not None else 0
        batch = 2
        if self.threads >= 8 and free >= 8:
            batch = 8
        elif self.threads >= 4 and free >= 4:
            batch = 4
        if self.device == "cuda":
            try:
                batch = 16 if torch.cuda.mem_get_info()[0] >= 5 * 1024**3 else 4
            except RuntimeError:
                self.use_cpu()
        while True:
            try:
                return self.model.transcribe_longform(str(wav), vad_model_path=str(vad),
                    fr_batch_size=batch, word_timestamps=True)
            except (RuntimeError, MemoryError, OSError) as exc:
                if batch > 1 and (isinstance(exc, MemoryError) or "out of memory" in str(exc).lower()
                                  or "allocate memory" in str(exc).lower()):
                    batch //= 2
                elif self.device == "cuda":
                    print(f"Retry on CPU: {exc}", file=sys.stderr)
                    self.model = None
                    self.use_cpu()
                    batch = 2
                else:
                    raise


def recognize(model, diarizer, directory, source, output):
    started = time.monotonic()
    with tempfile.TemporaryDirectory() as work:
        wav = Path(work) / "call.wav"
        subprocess.run([str(directory / "ffmpeg.exe"), "-nostdin", "-v", "error", "-i", str(source),
                        "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", str(wav)],
                       check=True, stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW)
        with wave.open(str(wav)) as audio:
            duration = audio.getnframes() / audio.getframerate()
            samples = np.frombuffer(audio.readframes(audio.getnframes()), dtype='<i2').astype('float32') / 32768.0
        asr_started = time.monotonic()
        result = model.transcribe(wav, directory / "vad.ckpt")
        speech = result["e2e"].segments
        diar_started = time.monotonic()
        turns = diarizer.process(samples, speech) if speech else []
        diar_seconds = time.monotonic() - diar_started
        segments = annotate(speech, turns)

    stem = f"{source.stem}-{uuid.uuid4().hex[:12]}"
    json_path, txt_path = output / (stem + ".json"), output / (stem + ".txt")
    elapsed = round(time.monotonic() - started, 2)
    record = dict(source=str(source), model=directory.name, device=model.device, duration=duration,
                  processing_seconds=elapsed, asr_seconds=round(diar_started-asr_started, 2),
                  diarization_seconds=round(diar_seconds, 2), segments=segments,
                  speaker_turns=[dict(start=t.start, end=t.end, speaker_id=f"SPEAKER_{t.speaker:02d}" if t.speaker is not None else None) for t in turns])
    txt_path.write_text("\n".join(f"[{timestamp(s['start'])} вЂ“ {timestamp(s['end'])}] {s['speaker_id'] or '?'} ({s['role']}): {s['text']}"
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
        model = Recognizer(directory)
        diarizer = Diarizer(directory, model.threads, model.device)
        emit("model_loaded", model=directory.name, device=model.device, seconds=time.monotonic()-started)
    except Exception as exc:
        traceback.print_exc(file=sys.stderr)
        emit("model_error", error=str(exc))
        return 1
    args.output_dir.mkdir(parents=True, exist_ok=True)
    failed = 0
    for source in args.files:
        emit("file_started", file=str(source))
        try:
            recognize(model, diarizer, directory, source, args.output_dir)
        except Exception as exc:
            failed += 1
            traceback.print_exc(file=sys.stderr)
            emit("file_error", file=str(source), error=str(exc))
    emit("batch_done", total=len(args.files), ok=len(args.files)-failed,
         failed=failed, seconds=time.monotonic()-started)
    return 0


if __name__ == "__main__":
    sys.exit(main())
