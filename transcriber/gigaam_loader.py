from pathlib import Path


def load_model(name, device="cpu", **options):
    import gigaam
    import gigaam.decoding as decoding
    from sentencepiece import SentencePieceProcessor
    class LocalTokenizer(SentencePieceProcessor):
        def load(self, model_file):
            return self.LoadFromSerializedProto(Path(model_file).read_bytes())

    original = decoding.SentencePieceProcessor
    decoding.SentencePieceProcessor = LocalTokenizer
    try:
        return gigaam.load_model(name, device=device, fp16_encoder=device == "cuda", **options)
    finally:
        decoding.SentencePieceProcessor = original
