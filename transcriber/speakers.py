"""Offline acoustic diarization, timestamp alignment and conservative role attribution."""
import re
from dataclasses import dataclass

import numpy as np
import onnxruntime as ort

import sherpa_onnx as sherpa


UNKNOWN = "не определено"
ROLE_CUES = {
    "менеджер": (
        r"\bменя зовут\b.{1,55}\b(?:образовательный центр|из образовательного центра)\b.{0,10}каменн\w* город",
        r"\b(?:звоню|звоним|беспокоит|представляю)\b.{0,65}\bкаменн\w* город",
        r"\b(?:предлагаем|проводим|организуем)\s+(?:вам\s+)?(?:курсы|обучение|переподготовку)",
        r"\b(?:могу|можем)\s+(?:вам\s+)?(?:направить|отправить|выслать)\s+(?:вам\s+)?(?:коммерческое предложение|программу обучения)",
    ),
    "клиент": (
        r"\b(?:можете|можно)\s+(?:мне|нам)\s+(?:прислать|отправить|направить)\s+(?:прайс|предложение|программу)",
        r"\b(?:наши|наших)\s+(?:педагоги|педагогов|учителя|учителей)\b",
        r"\b(?:мы|у нас)\b.{0,35}\b(?:учимся|обучаемся|проходим обучение)\b",
        r"\b(?:пришлите|направьте|отправьте)\s+(?:нам|мне)\s+(?:ваше\s+)?(?:предложение|программу|прайс)",
    ),
}


@dataclass
class Turn:
    start: float
    end: float
    speaker: int | None
    overlap: bool = False


class Diarizer:
    """One segmentation pass per 8 s, one embedding per local voice per window."""
    def __init__(self, directory):
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = max(2, (os.cpu_count() or 4) // 2)
        opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        providers = ["CUDAExecutionProvider", "CPUExecutionProvider"] if "CUDAExecutionProvider" in ort.get_available_providers() else ["CPUExecutionProvider"]
        self.seg = ort.InferenceSession(str(directory / "speaker-segmentation.onnx"), opts, providers=providers)
        self.emb = sherpa.SpeakerEmbeddingExtractor(sherpa.SpeakerEmbeddingExtractorConfig(
            model=str(directory / "speaker-embedding.onnx"), num_threads=opts.intra_op_num_threads))


    def process(self, samples, speech):
        rate = 16000
        # The supplied pyannote model outputs silence, three single voices,
        # then three overlapping pairs. Local voice indexes reset every window.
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
        # Average-link clustering of local embeddings by cosine similarity.
        matrix = np.array(vectors)
        similarity = matrix @ matrix.T
        np.fill_diagonal(similarity, -np.inf)
        clusters = [[i] for i in range(len(matrix))]
        while similarity.max() >= 0.32:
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

        # Bridge brief gaps in acoustic coverage inside one ASR phrase only.
        # Conflicting neighbours or marked simultaneous speech stay ambiguous.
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

    cues = {}
    for row in rows:
        if row["speaker_id"] is None:
            continue
        roles = cues.setdefault(row["speaker_id"], set())
        for role, patterns in ROLE_CUES.items():
            if any(re.search(p, row["text"].lower()) for p in patterns):
                roles.add(role)
    for row in rows:
        roles = cues.get(row["speaker_id"], set())
        row["role"] = next(iter(roles)) if len(roles) == 1 else UNKNOWN
    return rows
