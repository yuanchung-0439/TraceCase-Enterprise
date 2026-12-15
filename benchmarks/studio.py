"""Measure workflow services on disposable data, including real worker and lfx runs."""

import json
import platform
import sys
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

from .governance import phase
from enterprise.ledger import Ledger
from enterprise.jobs import Scheduler, pipeline
from enterprise.workflows import Studio, Save, Start, Target, Action
from enterprise.workflow_graph import linear, compile_graph, plan
from enterprise.seal import sign
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey


def main():
    user = "staff"
    roles = {user: "employee", "boss": "manager"}
    result = {}
    with TemporaryDirectory() as tmp:
        ledger = Ledger("sqlite:///" + tmp + "/bench")
        scheduler = Scheduler(ledger, roles)
        studio = Studio(ledger, roles)
        body = ("Travel public policy.\nTravel cost control.\n" * 30).encode()
        n = 20
        targets = [
            Target(doc=ledger.publish(user, f"doc{i}.txt", body)["doc"], version=1)
            for i in range(n)
        ]

        def save(*steps):
            return studio.save(
                user, Save(graph=linear("benchmark", ["manual", *steps, "report"]))
            )["id"]

        doc = save("dedup", "number", "stats")
        rag = save("summary", "cite")
        gate = save("dlp", "manager", "hash")
        chain = linear("100 nodes", ["manual", *(["stats"] * 98), "report"])
        result["catalog"] = phase(lambda i: len(studio.listing(user)["registry"]) == 96)
        result["compile100"] = phase(lambda i: len(compile_graph(chain)[2]) == 100, 100)
        result["versions"] = phase(lambda i: save("hash"), 20)
        result["permissions"] = phase(lambda i: not studio.listing("boss")["versions"])
        result["transform"] = phase(
            lambda i: studio.preview(user, doc, targets[i])["terminal"] == "report", n
        )
        result["lfx"] = phase(
            lambda i: pipeline("abc", [{"op": "uppercase"}]) == b"ABC", 4, 2
        )
        result["extractive"] = phase(
            lambda i: studio.preview(user, rag, targets[i])["timeline"][-2]["details"][
                "verified"
            ],
            n,
        )
        result["enqueue"] = phase(
            lambda i: studio.launch(user, gate, Start(targets=[targets[i]]))["jobs"], n
        )
        result["worker_gate"] = phase(lambda i: scheduler.tick(), n)
        reviews = studio.trace("boss")
        assert len(reviews) == n

        def approve(i):
            r = reviews[i]
            w = r["waiting"]
            return (
                studio.action(
                    "boss",
                    r["job"],
                    Action(
                        action="approve", node=w["node"], fingerprint=w["fingerprint"]
                    ),
                )["state"]
                == "queued"
            )

        result["approve"] = phase(approve, n)
        result["worker_finish"] = phase(lambda i: scheduler.tick(), n)
        result["draft"] = phase(
            lambda i: plan("摘要並交給主管覆核", None)["mode"] == "rules"
        )
        history = studio.trace(user)
        assert len(history) == n and all(x["state"] == "completed" for x in history)
        key = Ed25519PrivateKey.generate()
        result["sign"] = phase(
            lambda i: sign(studio.trace(user, history[i]["job"]), key)["signature"], n
        )
        ledger.engine.dispose()
    data = dict(
        at=datetime.now(timezone.utc).isoformat(),
        python=sys.version.split()[0],
        system=platform.system(),
        machine=platform.machine(),
        storage="SQLite",
        document_bytes=len(body),
        completed=n,
        phases=result,
    )
    Path("docs/performance/studio.json").write_text(json.dumps(data, indent=2) + "\n")
    print({k: v["p95_ms"] for k, v in result.items()})


if __name__ == "__main__":
    main()
