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
from speakers import annotate, Diarizer


def emit(event, **data):
    print(json.dumps(dict(event=event, **data), ensure_ascii=False), flush=True)


def timestamp(seconds):
    minutes, seconds = divmod(int(seconds), 60)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{seconds:02}"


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
        result = model.transcribe_longform(str(wav), vad_model_path=str(directory / "vad.ckpt"),
                                           fr_batch_size=2, word_timestamps=True)
        speech = result["e2e"].segments
        diar_started = time.monotonic()
        turns = diarizer.process(samples, speech) if speech else []
        diar_seconds = time.monotonic() - diar_started
        segments = annotate(speech, turns)

    stem = f"{source.stem}-{uuid.uuid4().hex[:12]}"
    json_path, txt_path = output / (stem + ".json"), output / (stem + ".txt")
    elapsed = round(time.monotonic() - started, 2)
    record = dict(source=str(source), model=directory.name, device="cpu", duration=duration,
                  processing_seconds=elapsed, asr_seconds=round(diar_started-asr_started, 2),
                  diarization_seconds=round(diar_seconds, 2), segments=segments,
                  speaker_turns=[dict(start=t.start, end=t.end, speaker_id=f"SPEAKER_{t.speaker:02d}" if t.speaker is not None else None) for t in turns])
    txt_path.write_text("\n".join(f"[{timestamp(s['start'])} – {timestamp(s['end'])}] {s['speaker_id'] or '?'} ({s['role']}): {s['text']}"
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
        diarizer = Diarizer(directory)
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
