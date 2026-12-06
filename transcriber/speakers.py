import os
import re
from pathlib import Path
from dataclasses import dataclass

import numpy as np
import onnxruntime as ort

import sherpa_onnx as sherpa


UNKNOWN = "не определено"
ROLE_CUES = {
    "менеджер": (
        (10, r"(?:меня зовут|звоню|образовательный центр).{0,70}каменн\w* город"),
        (5, r"(?:предлагаем|проводим|организуем).{0,35}(?:обучение|курсы|программы)"),
        (4, r"сколько у вас.{0,25}(?:педагог|учител|сотрудник)"),
        (5, r"(?:могу|давайте).{0,25}(?:направ|отправ|пришл).{0,35}(?:предложение|прайс|программ)"),
        (4, r"(?:могу услышать|можно услышать|могу вас слышать|соедините меня)"),
    ),
    "клиент": (
        (6, r"(?:пришлите|скиньте|направьте|отправьте|можете.{0,24}(?:слать|править|скинуть)).{0,40}(?:прайс|цен|предложение|стоимость|программ)"),
        (4, r"(?:наши|у нас).{0,25}(?:педагог|учител|воспитател)"),
        (4, r"(?:у нас|мы).{0,30}(?:учимся|обучаемся|проходим обучение|нет бюджета)"),
        (4, r"сколько (?:будет )?стоит.{0,25}(?:курс|обучение)"),
    ),
    "секретарь": (
        (10, r"\b(?:соединяю|соединю|переключаю|переключу|переведу звонок)\b"),
        (6, r"(?:директор\w*|руководител\w*|ее|его) (?:сегодня )?(?:нет|не будет|на совещании)"),
        (3, r"представьтесь|кто (?:ее |его )?спрашивает|как вас представить"),
    ),
}


def assign_roles(rows):
    evidence = {}
    for row in rows:
        voice = row["speaker_id"]
        if voice is None:
            continue
        votes = evidence.setdefault(voice, {role: {} for role in ROLE_CUES})
        text = row["text"].lower().replace("ё", "е")
        for role, rules in ROLE_CUES.items():
            for weight, pattern in rules:
                if re.search(pattern, text):
                    votes[role][pattern] = weight
        if row["start"] < 30 and re.search(r"представьтесь|кто (?:ее |его )?спрашивает", text):
            votes["секретарь"]["opening"] = 1

    decisions = {}
    for voice, votes in evidence.items():
        ranked = sorted(((sum(v.values()), role) for role, v in votes.items()), reverse=True)
        best, role = ranked[0]
        second = ranked[1][0]
        if best >= 4 and best - second >= 3 and second < 6:
            decisions[voice] = (role, round((best - second) / (best + 3), 2), "weighted_rules")
        else:
            decisions[voice] = (UNKNOWN, 0, "conflict" if second else "insufficient")
    for row in rows:
        role, confidence, source = decisions.get(row["speaker_id"], (UNKNOWN, 0, "no_voice"))
        if role == "менеджер" and re.search(r"\bслушаю(?: вас)?[.!]?$", row["text"].lower()):
            role, confidence, source = UNKNOWN, 0, "conflict"
        row.update(role=role, role_confidence=confidence, role_source=source)


@dataclass
class Turn:
    start: float
    end: float
    speaker: int | None
    overlap: bool = False


class Diarizer:
    def __init__(self, directory, threads=2, device="cpu"):
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = min(threads, 4)
        providers = ["CPUExecutionProvider"]
        if device == "cuda" and "CUDAExecutionProvider" in ort.get_available_providers():
            providers.insert(0, "CUDAExecutionProvider")
        path = str(directory / "speaker-segmentation.onnx")
        try:
            self.seg = ort.InferenceSession(path, opts, providers=providers)
        except (RuntimeError, ValueError):
            if len(providers) == 1:
                raise
            self.seg = ort.InferenceSession(path, opts, providers=["CPUExecutionProvider"])
        # Sherpa needs an ASCII filename on Windows.
        previous = Path.cwd()
        try:
            os.chdir(directory)
            self.emb = sherpa.SpeakerEmbeddingExtractor(sherpa.SpeakerEmbeddingExtractorConfig(
                model="speaker-embedding.onnx", num_threads=opts.intra_op_num_threads))
        finally:
            os.chdir(previous)

    def process(self, samples, speech):
        rate = 16000
        turns, vectors, lengths = [], [], []
        for offset in range(0, len(samples), 8 * rate):
            start, end = offset / rate, min(offset / rate + 8, len(samples) / rate)
            if not any(seg.start < end and seg.end > start for seg in speech):
                continue
            left = offset - rate
            window = np.zeros(10 * rate, dtype=np.float32)
            lo, hi = max(0, left), min(len(samples), left + len(window))
            window[lo-left:hi-left] = samples[lo:hi]
            scores = self.seg.run(None, {"x": window[None, None, :]})[0][0]
            labels = scores.argmax(axis=-1)
            edges = np.r_[0, np.flatnonzero(np.diff(labels)) + 1, len(labels)]
            local = []
            for i, j in zip(edges, edges[1:]):
                a = max(start, (left + 495 + i * 270 - 135) / rate)
                b = min(end, (left + 495 + j * 270 - 135) / rate)
                label = int(labels[i])
                if b > a and label:
                    local.append((a, b, label))
            ids = {}
            for label in (1, 2, 3):
                pieces = [samples[round(a*rate):round(b*rate)] for a,b,k in local if k == label]
                if not pieces:
                    continue
                audio = np.concatenate(pieces)
                if len(audio) < rate * 0.65:
                    continue
                stream = self.emb.create_stream()
                stream.accept_waveform(rate, audio[:4*rate])
                stream.input_finished()
                if self.emb.is_ready(stream):
                    vector = np.array(self.emb.compute(stream))
                    ids[label] = len(vectors)
                    vectors.append(vector / max(np.linalg.norm(vector), 1e-8))
                    lengths.append(len(audio) / rate)
            turns.extend(Turn(a, b, ids.get(k), k > 3) for a,b,k in local)

        if not vectors:
            return turns
        matrix = np.array(vectors)
        similarity = matrix @ matrix.T
        np.fill_diagonal(similarity, -np.inf)
        clusters = [[i] for i in range(len(matrix))]
        threshold = 0.32
        if len(matrix) >= 8:
            typical = np.median(similarity.max(axis=1))
            threshold = float(np.clip(typical * 0.55, 0.29, 0.36))
        while similarity.max() >= threshold:
            i,j = np.unravel_index(similarity.argmax(), similarity.shape)
            ni,nj = len(clusters[i]),len(clusters[j])
            merged = (ni * similarity[i] + nj * similarity[j]) / (ni + nj)
            similarity[i,:] = similarity[:,i] = merged
            similarity[j,:] = similarity[:,j] = -np.inf
            similarity[i,i] = -np.inf
            clusters[i].extend(clusters[j])
            clusters[j] = []
        groups = [g for g in clusters if sum(lengths[k] for k in g) >= 2.0]
        mapping = {k: speaker for speaker,g in enumerate(groups) for k in g}
        for turn in turns:
            turn.speaker = mapping.get(turn.speaker)
        return turns


def annotate(segments, turns):
    rows = []
    cursor = 0
    for segment in segments:
        words = segment.words or []
        if "".join(w.text for w in words).replace(" ", "") != segment.text.replace(" ", ""):
            words = []
        words = words or [segment]
        labels = []
        blocked = []
        for word in words:
            while cursor < len(turns) and turns[cursor].end <= word.start:
                cursor += 1
            by_voice = {}
            simultaneous = 0.0
            for index in range(cursor, len(turns)):
                turn = turns[index]
                if turn.start >= word.end:
                    break
                duration = max(0, min(turn.end, word.end) - max(turn.start, word.start))
                if turn.overlap:
                    simultaneous += duration
                elif turn.speaker is not None:
                    by_voice[turn.speaker] = by_voice.get(turn.speaker, 0) + duration
            length = max(word.end - word.start, 0.001)
            blocked.append(simultaneous / length >= 0.35 or len(by_voice) > 1)
            label = max(by_voice, key=by_voice.get) if by_voice else None
            labels.append(label if by_voice.get(label, 0) >= 0.35 * length else None)
        i = 0
        while i < len(words):
            if labels[i] is not None or blocked[i]:
                i += 1
                continue
            j = i + 1
            while j < len(words) and labels[j] is None and not blocked[j]:
                j += 1
            left = labels[i-1] if i else None
            right = labels[j] if j < len(words) else None
            span = (words[j].start if right is not None else words[j-1].end) - (
                words[i-1].end if left is not None else words[i].start)
            if span <= 0.85 and (left == right or i == 0 or j == len(words)):
                labels[i:j] = [left if left is not None else right] * (j-i)
            i = j
        original = labels.copy()
        for k in range(1, len(words) - 1):
            if any(blocked[k-1:k+2]) or original[k-1] is None or original[k-1] != original[k+1]:
                continue
            if words[k+1].start - words[k-1].end > 0.45:
                continue
            if re.search(r"[.!?]$", words[k-1].text.strip()) or re.fullmatch(
                    r"(да|нет|ага|угу|алло|хорошо)\W*", words[k].text.strip().lower()):
                continue
            labels[k] = original[k-1]

        i = 0
        while i < len(words):
            j = i + 1
            while j < len(words) and labels[j] == labels[i] and blocked[j] == blocked[i]:
                j += 1
            speaker = labels[i] if not blocked[i] else None
            text = segment.text if i == 0 and j == len(words) else " ".join(w.text.strip() for w in words[i:j])
            if text.strip():
                rows.append(dict(start=round(words[i].start, 2), end=round(words[j-1].end, 2),
                                 speaker_id=f"SPEAKER_{speaker:02d}" if speaker is not None else None,
                                 text=text.strip()))
            i = j
    for left, middle, right in zip(rows, rows[1:], rows[2:]):
        if (middle["speaker_id"] is None and left["speaker_id"] is not None
                and left["speaker_id"] == right["speaker_id"]
                and right["start"] - left["end"] <= 1.1
                and not re.search(r"[.!?]$", left["text"])
                and middle["text"].isalpha()
                and middle["text"].lower() not in {"да", "нет", "ага", "угу", "алло"}):
            middle["speaker_id"] = left["speaker_id"]

    merged = []
    for row in rows:
        if merged:
            prev = merged[-1]
            gap = row["start"] - prev["end"]
            if (prev["start"] < 30 and 0 <= gap <= 0.55 and prev["text"].endswith(",")
                    and re.fullmatch(r"слушаю[.!]?", row["text"], re.I)):
                prev.update(text=prev["text"] + " " + row["text"], end=row["end"], speaker_id=None)
                continue
            if (prev["speaker_id"] is None and 0 <= gap <= 0.55
                    and re.fullmatch(r"представьтесь,?", prev["text"], re.I)
                    and re.fullmatch(r"пожалуйста[.!?]?", row["text"], re.I)):
                prev["speaker_id"] = row["speaker_id"]
            if (prev["speaker_id"] == row["speaker_id"] and 0 <= gap <= 0.55
                    and row["end"] - prev["start"] <= 18
                    and not re.search(r"[.!?]$", prev["text"])):
                prev["text"] += " " + row["text"]
                prev["end"] = row["end"]
                continue
        merged.append(row)
    assign_roles(merged)
    for index, row in enumerate(merged[:3]):
        if (row["start"] < 10 and row["speaker_id"] is None
                and re.search(r", слушаю[.!]?$", row["text"], re.I)
                and any(r["role"] == "секретарь" and r["start"] < 30
                        for r in merged[index+1:index+4])):
            row.update(role="секретарь", role_confidence=0.5, role_source="opening_context")
    return merged
