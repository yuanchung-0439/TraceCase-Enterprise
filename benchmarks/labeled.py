"""Aggregate local, labeled injection fixtures. Prompts are never exported."""

from pathlib import Path
import json
import hashlib
import sys
from .governance import evaluate, phase
from enterprise.dlp import analyze, capabilities
from enterprise.governance import Rules


def run(folder):
    services = capabilities()
    if not services.get("zh"):
        raise ValueError("請先啟動防護服務")
    rows = []
    sources = {}
    for file, label in (("attack_v1.jsonl", True), ("benign_v1.jsonl", False)):
        data = (folder / file).read_bytes()
        sources[file] = hashlib.sha256(data).hexdigest()
        rows.extend(
            (label, json.loads(line)["prompt"]) for line in data.splitlines() if line
        )
    predictions = []
    model = []
    judge = 0

    def trial(i):
        nonlocal judge
        target, value = rows[i]
        _, fields, details = analyze(value, Rules())
        result = (target, bool(fields.keys() & {"疑似提示指令", "憑證格式"}))
        predictions.append(result)
        if details:
            model.append(result)
            judge += int(details["reviewed"])
        return True

    workload = phase(trial, len(rows), 1)
    report = dict(
        services=services,
        sources=sources,
        workload=workload,
        combined=evaluate(predictions),
        classifier_path=evaluate(model),
        judge_reviews=judge,
    )
    Path("docs/performance/labeled.json").write_text(
        json.dumps(report, indent=2) + "\n"
    )
    print(report["combined"])


if __name__ == "__main__":
    run(Path(sys.argv[1]))
