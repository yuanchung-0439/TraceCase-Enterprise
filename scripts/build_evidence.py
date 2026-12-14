"""Recompute held-out confidence histograms from a local MalChronos experiment."""
import argparse
import csv
import hashlib
import json
from collections import Counter
from pathlib import Path

import numpy as np
import torch
from sklearn.preprocessing import StandardScaler
from torch import nn


def read(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def require(ok, message):
    if not ok:
        raise ValueError(message)


@torch.inference_mode()
def build(root, experiment):
    folder = root / experiment
    config = json.loads((folder / "config.json").read_text())
    rows = read(folder / "splits.csv")
    require(len({r["digest"] for r in rows}) == len(rows), "duplicate feature vectors")
    split = {"train": [], "val": [], "test": []}
    for row in rows:
        key = "train" if row["month"] < config["val"] else "val" if row["month"] < config["test"] else "test"
        require(key == row["time"], "incorrect chronological split")
        split[key].append(row)
    names = sorted({r["family"] for r in split["train"]})
    checkpoint = torch.load(folder / "time/best.pt", map_location="cpu", weights_only=True)
    require(checkpoint["families"] == names, "training labels changed")
    model = nn.Sequential(nn.Linear(2381, 256), nn.ReLU(), nn.Dropout(0.3),
                          nn.Linear(256, 128), nn.ReLU(), nn.Linear(128, len(names)))
    model.load_state_dict(checkpoint["state"])
    model.eval()
    with np.load(root / "data/bodmas.npz", allow_pickle=False) as data:
        x = data["X"]
    require(x.ndim == 2 and x.shape[1] == 2381, "invalid BODMAS matrix")
    for row in rows:
        index = int(row["source_row"])
        require(0 <= index < len(x) and hashlib.sha256(x[index].tobytes()).hexdigest() == row["digest"],
                "feature index mismatch")
    scaler = StandardScaler().fit(x[[int(r["source_row"]) for r in split["train"]]])
    with np.load(folder / "time/scale.npz", allow_pickle=False) as scale:
        require(np.allclose(scale["mean"], scaler.mean_) and np.allclose(scale["scale"], scaler.scale_),
                "training scaler mismatch")
    reference = read(folder / "time/predictions.csv")
    expected = {r["digest"]: r for r in reference}
    require(len(expected) == len(reference) == len(split["test"]), "invalid test coverage")
    bins = Counter()
    for part in ("val", "test"):
        group = split[part]
        for offset in range(0, len(group), 256):
            batch = group[offset:offset+256]
            features = scaler.transform(x[[int(r["source_row"]) for r in batch]])
            inputs = torch.from_numpy(features.clip(-10, 10).astype("float32"))
            scores, indices = model(inputs).softmax(1).max(1)
            for row, score, idx in zip(batch, scores.tolist(), indices.tolist()):
                predicted = names[idx]
                if part == "test":
                    ref = expected[row["digest"]]
                    require((predicted, row["family"], row["month"]) ==
                            (ref["prediction"], ref["family"], ref["month"]), "prediction drift")
                kind = "unseen" if row["family"] not in names else "correct" if predicted == row["family"] else "wrong"
                bins[part, row["month"], int(score * 100), kind] += 1
    return {"version": 1, "seed": int(config["seed"]), "epoch": int(checkpoint["epoch"]),
            "families": len(names), "bins": [[*key, n] for key, n in sorted(bins.items())]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    parser.add_argument("--experiment", default="results/bodmas")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    result = build(args.root, args.experiment)
    args.out.write_text(json.dumps(result, separators=(",", ":")) + "\n")
    print(args.out, Counter({p: sum(b[4] for b in result["bins"] if b[0] == p) for p in ("val", "test")}))
