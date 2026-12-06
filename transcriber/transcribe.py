<<<<<<< Updated upstream
import argparse
import gc
import json
import os
import sys
import time
import traceback
import zlib
from pathlib import Path

if getattr(sys, "frozen", False):
    SCRIPT_DIR = Path(sys.executable).resolve().parent.parent
else:
    SCRIPT_DIR = Path(__file__).resolve().parent
PROMPT_FILE = SCRIPT_DIR / "prompt.txt"
HOTWORDS_FILE = SCRIPT_DIR / "hotwords.txt"


def setup_output() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")


def emit(event: str, **data) -> None:
    sys.stdout.write(json.dumps({"event": event, **data}, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def log(message: str) -> None:
    print(message, file=sys.stderr, flush=True)


def setup_cuda_dlls() -> None:
    if os.name != "nt":
        return
    try:
        import nvidia
    except ImportError:
        log("Пакеты nvidia-*-cu12 не установлены — для --device cuda нужны библиотеки CUDA.")
        return

    for root in nvidia.__path__:
        for sub in ("cublas", "cudnn", "cuda_runtime"):
            bin_dir = Path(root) / sub / "bin"
            if bin_dir.is_dir():
                os.add_dll_directory(str(bin_dir))
                os.environ["PATH"] = str(bin_dir) + os.pathsep + os.environ.get("PATH", "")


def get_system_ram_gb() -> float:
    """Возвращает объём физической ОЗУ в ГБ без сторонних библиотек."""
    if os.name == "nt":
        import ctypes

        class MEMORYSTATUSEX(ctypes.Structure):
            _fields_ = [
                ("dwLength", ctypes.c_ulong),
                ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong),
                ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong),
                ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong),
                ("ullAvailVirtual", ctypes.c_ulonglong),
                ("sullAvailExtendedVirtual", ctypes.c_ulonglong),
            ]

        stat = MEMORYSTATUSEX()
        stat.dwLength = ctypes.sizeof(stat)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(stat)):
            return stat.ullTotalPhys / (1024 ** 3)
    elif hasattr(os, "sysconf") and "SC_PHYS_PAGES" in os.sysconf_names:
        pages = os.sysconf("SC_PHYS_PAGES")
        page_size = os.sysconf("SC_PAGE_SIZE")
        return (pages * page_size) / (1024 ** 3)
    return 8.0


def get_physical_cores() -> int:
    logical = os.cpu_count() or 4
    return max(2, logical // 2) if logical >= 6 else logical


def choose_safe_batch_size(device: str, model_name: str, ram_gb: float) -> int:
    if device == "cuda":
        return 16

    is_heavy_model = any(k in model_name.lower() for k in ("medium", "large"))
    if ram_gb <= 9.0:
        return 1 if is_heavy_model else 2
    return 2 if is_heavy_model else 4


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Транскрибация записей локальной моделью Whisper")
    p.add_argument("files", nargs="+", help="файлы записей (аудио или видео)")
    p.add_argument("--model", required=True, help="путь к папке модели, например ..\\models\\small")
    p.add_argument("--output-dir", required=True, help="куда сохранять .json и .txt")
    p.add_argument("--device", choices=["cpu", "cuda"], default="cpu")
    p.add_argument("--compute-type", default=None,
                   help="по умолчанию int8 для cpu и int8_float16 для cuda")
    p.add_argument("--language", default="ru", help="код языка или auto")
    p.add_argument("--initial-prompt", default=None, help="подсказка: термины, названия курсов")
    p.add_argument("--hotwords", default=None, help="слова, которые модель должна узнавать")
    p.add_argument("--no-prompt", action="store_true",
                   help="не использовать подсказку и hotwords (для сравнения качества)")
    p.add_argument("--no-vad", action="store_true", help="не вырезать тишину (фильтр VAD включён по умолчанию)")
    # Баланс скорости и качества для телефонного аудио: beam_size=2 не глотает слова и почти не медленнее 1
    p.add_argument("--beam-size", type=int, default=2,
                   help="размер луча (по умолчанию 2 — оптимально для скорости и качества)")
    p.add_argument("--batch-size", type=int, default=None,
                   help="размер батча (автовыбор под GPU/CPU и объём ОЗУ)")
    p.add_argument("--threads", type=int, default=0,
                   help="число потоков CPU (0 = авто по физическим ядрам)")
    return p.parse_args()


def read_text_file(path: Path) -> str | None:
    if not path.is_file():
        return None
    text = " ".join(path.read_text(encoding="utf-8-sig").split())
    return text or None


def resolve_prompt(args) -> None:
    if args.no_prompt:
        args.initial_prompt = None
        args.hotwords = None
        return
    if args.initial_prompt is None:
        args.initial_prompt = read_text_file(PROMPT_FILE)
    if args.hotwords is None:
        args.hotwords = read_text_file(HOTWORDS_FILE)


def fmt_time(seconds: float) -> str:
    total = int(seconds)
    h, rest = divmod(total, 3600)
    m, s = divmod(rest, 60)
    return f"{h}:{m:02d}:{s:02d}" if h else f"{m:02d}:{s:02d}"


def unique_stem(stem: str, used: set) -> str:
    """Два файла с одинаковым именем из разных папок не перезапишут друг друга."""
    name, n = stem, 2
    while name.lower() in used:
        name = f"{stem}_{n}"
        n += 1
    used.add(name.lower())
    return name


def is_hallucination(text: str, start: float, end: float, avg_logprob: float, no_speech_prob: float) -> bool:
    """Отсеивает галлюцинации на гудках, паузах и зацикливаниях."""
    cleaned = text.strip()
    if not cleaned:
        return True

    duration = max(0.0, end - start)

    # 1. Короткие вставки (< 3 сек) на гудках/дыхании имеют низкую уверенность или высокий no_speech_prob
    if duration < 3.0 and (no_speech_prob > 0.45 or avg_logprob < -1.05):
        return True

    # 2. Высокая вероятность тишины при низкой уверенности модели
    if no_speech_prob > 0.6 and avg_logprob < -0.95:
        return True

    # 3. Критически низкая уверенность распознавания на любом участке
    if avg_logprob < -1.35:
        return True

    # 4. Детектор зацикливания (аналог compression_ratio_threshold)
    raw = cleaned.encode("utf-8")
    if len(raw) > 20:
        compression_ratio = len(raw) / len(zlib.compress(raw))
        if compression_ratio > 2.4:
            return True

    return False


def transcribe_file(pipeline, model, path: Path, args, out_dir: Path, used_names: set, model_name: str) -> None:
    if not path.is_file():
        raise FileNotFoundError("файл не найден")
    if path.stat().st_size == 0:
        raise ValueError("пустой файл")

    started = time.perf_counter()
    language = None if args.language == "auto" else args.language

    vad_params = {
        "threshold": 0.52,              # Чуть выше дефолта (0.5): не режет тихую речь, но отсекает фон
        "min_silence_duration_ms": 400, # Не разрывает фразу на коротких вдохах
        "min_speech_duration_ms": 400,  # Игнорирует короткие гудки и щелчки (< 0.4 сек)
        "max_speech_duration_s": 15,    # Не даёт окну разрастись до 30 сек и уйти в цикл
        "speech_pad_ms": 250,           # Достаточный отступ, чтобы не съедать начало/конец слов
    }

    if not args.no_vad and args.batch_size > 1 and pipeline is not None:
        segments_iter, info = pipeline.transcribe(
            str(path),
            batch_size=args.batch_size,
            language=language,
            initial_prompt=args.initial_prompt or None,
            hotwords=args.hotwords or None,
            beam_size=args.beam_size,
            vad_parameters=vad_params,
            without_timestamps=False,
            repetition_penalty=1.05,    # Мягкий штраф: не ломает естественную речь, но гасит циклы
            no_repeat_ngram_size=3,
        )
    else:
        segments_iter, info = model.transcribe(
            str(path),
            language=language,
            initial_prompt=args.initial_prompt or None,
            hotwords=args.hotwords or None,
            vad_filter=not args.no_vad,
            vad_parameters=vad_params,
            beam_size=args.beam_size,
            condition_on_previous_text=False,
            temperature=0.0,
            repetition_penalty=1.05,
            no_repeat_ngram_size=3,
            compression_ratio_threshold=2.4,
            no_speech_threshold=0.6,
        )

    duration = float(info.duration or 0)

    segments = []
    last_percent = -1
    for s in segments_iter:
        if duration > 0:
            percent = min(99, int(s.end / duration * 100))
            if percent != last_percent:
                emit("progress", file=str(path), percent=percent)
                last_percent = percent

        if is_hallucination(s.text, s.start, s.end, s.avg_logprob, s.no_speech_prob):
            continue

        segments.append({
            "start": round(s.start, 2),
            "end": round(s.end, 2),
            "text": s.text.strip(),
            "avg_logprob": round(s.avg_logprob, 3),
            "no_speech_prob": round(s.no_speech_prob, 3),
        })

    processing = time.perf_counter() - started

    stem = unique_stem(path.stem, used_names)
    json_path = out_dir / f"{stem}.json"
    txt_path = out_dir / f"{stem}.txt"

    json_path.write_text(json.dumps({
        "source": str(path),
        "model": model_name,
        "device": args.device,
        "language": info.language,
        "duration": round(duration, 2),
        "processing_seconds": round(processing, 2),
        "initial_prompt": args.initial_prompt,
        "hotwords": args.hotwords,
        "vad": not args.no_vad,
        "segments": segments,
    }, ensure_ascii=False, indent=2), encoding="utf-8")

    lines = [f"[{fmt_time(s['start'])} – {fmt_time(s['end'])}] {s['text']}" for s in segments]
    txt_path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    emit("file_done",
         file=str(path),
         json=str(json_path),
         txt=str(txt_path),
         duration=round(duration, 2),
         processing=round(processing, 2),
         segments=len(segments),
         language=info.language)

# Освобождение промежуточных буферов между файлами для систем с 8 ГБ ОЗУ
gc.collect()

def main() -> int:
    setup_output()
    args = parse_args()
    resolve_prompt(args)

    if args.compute_type is None:
        args.compute_type = "float16" if args.device == "cuda" else "int8"

    if args.batch_size is None:
        args.batch_size = 16 if args.device == "cuda" else 4

    cpu_threads = args.threads if args.threads > 0 else get_physical_cores()

    model_dir = Path(args.model)
    if not model_dir.is_dir():
        emit("model_error", error=f"папка модели не найдена: {model_dir}")
        return 1

    if args.device == "cuda":
        setup_cuda_dlls()

    out_dir = Path(args.output_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    from faster_whisper import BatchedInferencePipeline, WhisperModel

    try:
        t0 = time.perf_counter()
        model = WhisperModel(
            str(model_dir),
            device=args.device,
            compute_type=args.compute_type,
            cpu_threads=cpu_threads,
            num_workers=1,
        )
        pipeline = BatchedInferencePipeline(model=model)
        emit("model_loaded",
             model=model_dir.name,
             device=args.device,
             compute_type=args.compute_type,
             batch_size=args.batch_size,
             seconds=round(time.perf_counter() - t0, 2),
             initial_prompt=args.initial_prompt,
             hotwords=args.hotwords,
             vad=not args.no_vad)
    except Exception as e:
        log(traceback.format_exc())
        hint = " (проверьте библиотеки CUDA или запустите с --device cpu)" if args.device == "cuda" else ""
        emit("model_error", error=f"{e}{hint}")
        return 1

    batch_start = time.perf_counter()
    used_names: set = set()
    ok = failed = 0

    for file_arg in args.files:
        path = Path(file_arg)
        emit("file_started", file=str(path))
        try:
            transcribe_file(pipeline, model, path, args, out_dir, used_names, model_dir.name)
            ok += 1
        except Exception as e:
            failed += 1
            log(f"Ошибка в файле {path}:\n{traceback.format_exc()}")
            emit("file_error", file=str(path), error=str(e) or e.__class__.__name__)

    emit("batch_done",
         total=len(args.files),
         ok=ok,
         failed=failed,
         seconds=round(time.perf_counter() - batch_start, 2))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
=======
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
from speakers import annotate, Diarizer


def emit(event, **data):
    print(json.dumps(dict(event=event, **data), ensure_ascii=False), flush=True)


def timestamp(seconds):
    minutes, seconds = divmod(int(seconds), 60)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{seconds:02}"


def get_optimal_runtime():
    # Allow explicit override via env var (e.g., KAMGOROD_DEVICE=cpu to test target i5 on dev)
    forced = os.environ.get("KAMGOROD_DEVICE", "").strip().lower()
    if forced == "cpu" or not torch.cuda.is_available():
        # Use physical cores (typically 4-6 on Intel i5) to avoid Hyper-Threading thrashing
        phys_cores = max(1, (os.cpu_count() or 4) // 2)
        torch.set_num_threads(phys_cores)
        return "cpu", False, 8  # batch_size=8 is optimal for AVX2 CPU without RAM spikes
    return "cuda", True, 32      # batch_size=32 + FP16 saturates RTX 4060 cleanly


def recognize(model, diarizer, directory, source, output, device, batch_size):
    started = time.monotonic()
    with tempfile.TemporaryDirectory() as work:
        wav = Path(work) / "call.wav"
        subprocess.run(
            [
                str(directory / "ffmpeg.exe"), "-nostdin", "-v", "error", "-i", str(source),
                "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", str(wav)
            ],
            check=True, stdout=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW
        )
        with wave.open(str(wav)) as audio:
            duration = audio.getnframes() / audio.getframerate()
            samples = np.frombuffer(audio.readframes(audio.getnframes()), dtype='<i2').astype('float32') / 32768.0

        asr_started = time.monotonic()
        with torch.inference_mode():
            result = model.transcribe_longform(
                str(wav),
                vad_model_path=str(directory / "vad.ckpt"),
                fr_batch_size=batch_size,
                word_timestamps=True
            )
        speech = result["e2e"].segments
        diar_started = time.monotonic()
        turns = diarizer.process(samples, speech) if speech else []
        diar_seconds = time.monotonic() - diar_started
        segments = annotate(speech, turns)

    stem = f"{source.stem}-{uuid.uuid4().hex[:12]}"
    json_path, txt_path = output / (stem + ".json"), output / (stem + ".txt")
    elapsed = round(time.monotonic() - started, 2)
    record = dict(
        source=str(source), model=directory.name, device=device, duration=duration,
        processing_seconds=elapsed, asr_seconds=round(diar_started - asr_started, 2),
        diarization_seconds=round(diar_seconds, 2), segments=segments,
        speaker_turns=[
            dict(start=t.start, end=t.end, speaker_id=f"SPEAKER_{t.speaker:02d}" if t.speaker is not None else None)
            for t in turns
        ]
    )
    txt_path.write_text(
        "\n".join(
            f"[{timestamp(s['start'])} – {timestamp(s['end'])}] {s['speaker_id'] or '?'} ({s['role']}): {s['text']}"
            for s in segments
        ),
        encoding="utf-8"
    )
    json_path.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
    emit(
        "file_done", file=str(source), json=str(json_path), txt=str(txt_path),
        duration=duration, processing=elapsed, segments=len(segments)
    )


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

    device, use_fp16, batch_size = get_optimal_runtime()
    started = time.monotonic()
    try:
        import gigaam
        model = gigaam.load_model(str(directory / "v4_rnnt.ckpt"), device=device, fp16_encoder=use_fp16)
        diarizer = Diarizer(directory)
        emit("model_loaded", model=directory.name, device=device, seconds=time.monotonic() - started)
    except Exception as exc:
        traceback.print_exc(file=sys.stderr)
        emit("model_error", error=str(exc))
        return 1

    args.output_dir.mkdir(parents=True, exist_ok=True)
    failed = 0
    for source in args.files:
        emit("file_started", file=str(source))
        try:
            recognize(model, diarizer, directory, source, args.output_dir, device, batch_size)
        except Exception as exc:
            failed += 1
            traceback.print_exc(file=sys.stderr)
            emit("file_error", file=str(source), error=str(exc))
    emit(
        "batch_done", total=len(args.files), ok=len(args.files) - failed,
        failed=failed, seconds=time.monotonic() - started
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
>>>>>>> Stashed changes
