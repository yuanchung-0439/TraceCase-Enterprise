"""Pair Malimg predictions locally. Publish only contingency counts."""
import argparse
import csv
import json
from pathlib import Path


def predictions(path):
    result = {}
    with path.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            key = row["digest"]
            if not key or key in result or not row["family"] or not row["prediction"]:
                raise ValueError("Invalid or duplicate prediction")
            result[key] = (row["family"], row["family"] == row["prediction"])
    return result


def compare(root):
    group = root / "results/malimg"
    models = {key: predictions(group / key / "predictions.csv")
              for key in ("cnn_ce", "resnet_ce", "imagenet_ce")}
    candidate = models.pop("imagenet_ce")
    if not candidate:
        raise ValueError("Missing test data")
    pairs = {}
    for name, baseline in models.items():
        if candidate.keys() != baseline.keys():
            raise ValueError("Unpaired samples")
        counts = dict(both=0, improved=0, regressed=0, neither=0)
        for key, (label, new) in candidate.items():
            truth, old = baseline[key]
            if label != truth:
                raise ValueError("Inconsistent label")
            outcome = ("both" if old else "improved") if new else ("regressed" if old else "neither")
            counts[outcome] += 1
        pairs[name] = counts
    return pairs


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    args.out.write_text(json.dumps(compare(args.root), indent=2) + "\n")
