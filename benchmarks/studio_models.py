"""Optional Ollama integration check using a synthetic travel policy."""

import json
from pathlib import Path
from tempfile import TemporaryDirectory
import time

from enterprise.ledger import Ledger
from enterprise.workflows import Studio, Save, Target
from enterprise.workflow_graph import linear, plan


def main():
    model = "qwen3:4b-instruct"
    embedding = "bge-m3:latest"
    result = dict(model=model, embedding=embedding)
    with TemporaryDirectory() as tmp:
        ledger = Ledger("sqlite:///" + tmp + "/db")
        user = "employee"
        studio = Studio(ledger, {user: "employee"}, model, embedding)
        doc = ledger.publish(
            user,
            "policy.txt",
            "差旅核銷必須檢附發票。主管須在三天內完成審核。".encode(),
        )
        start = time.perf_counter()
        draft = plan("遮罩個資後交由主管覆核", model)
        assert draft["mode"] == "ollama", draft["mode"]
        result["draft"] = [n["kind"] for n in draft["graph"]["nodes"]]
        result["draft_s"] = round(time.perf_counter() - start, 3)
        for kind in ("question", "semantic"):
            start = time.perf_counter()
            graph = linear(
                kind,
                [
                    "manual",
                    kind,
                    *(["context"] if kind == "semantic" else []),
                    "cite",
                    "report",
                ],
            )
            graph.nodes[1].arg = "差旅核銷需要檢附什麼"
            if kind == "semantic":
                graph.nodes[2].arg = "1"
            path = studio.save(user, Save(graph=graph))["id"]
            trace = studio.preview(user, path, Target(doc=doc["doc"], version=1))
            assert (
                "發票" in trace["excerpt"]
                and trace["timeline"][-2]["details"]["verified"]
            )
            result[kind] = trace["timeline"][1]["details"]
            result[kind + "_s"] = round(time.perf_counter() - start, 3)
        ledger.engine.dispose()
    Path("docs/performance/studio-models.json").write_text(
        json.dumps(result, indent=2) + "\n"
    )
    print(result)


if __name__ == "__main__":
    main()
