"""Offline quality tools. All model arguments are local directories."""
import argparse
import json
from pathlib import Path


def examples(path):
    rows = [json.loads(line) for line in Path(path).read_text("utf-8-sig").splitlines() if line.strip()]
    if not rows:
        raise ValueError("Пустая экспертная выборка")
    return rows


def audit(args):
    from transformers import pipeline
    check = pipeline("text-classification", model=args.model, tokenizer=args.model, device=-1)
    with Path(args.output).open("w", encoding="utf-8") as out:
        for row in examples(args.data):
            prediction = check({"text": row["episode"], "text_pair": row["claim"]},
                               truncation="only_first", top_k=None)
            out.write(json.dumps({**row, "nli": prediction}, ensure_ascii=False) + "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    cmd = parser.add_subparsers(required=True).add_parser("audit")
    cmd.add_argument("--data", required=True)
    cmd.add_argument("--output", required=True)
    cmd.add_argument("--model", required=True)
    audit(parser.parse_args())
