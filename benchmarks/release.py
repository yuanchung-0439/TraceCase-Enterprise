"""Exercise release workflows against a new loopback database only."""

import argparse
import json
import platform
import socket
import time
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread

import httpx
import uvicorn

from benchmarks.run import call, phase, runtime
from enterprise.server import make_app


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--documents", type=int, default=48)
    parser.add_argument("--seconds", type=int, default=5)
    parser.add_argument("--model")
    parser.add_argument("--embedding")
    args = parser.parse_args()
    assert args.documents >= 48 and args.seconds >= 1
    rows = []
    with TemporaryDirectory() as tmp, socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        app = make_app(
            "sqlite:///" + tmp + "/release.db",
            demo=True,
            model=args.model,
            embedding=args.embedding,
        )
        server = uvicorn.Server(
            uvicorn.Config(app, access_log=False, log_level="error")
        )
        thread = Thread(target=server.run, kwargs={"sockets": [sock]}, daemon=True)
        thread.start()
        try:
            for _ in range(100):
                if server.started:
                    break
                time.sleep(0.1)

            def publish(i):
                r = call(
                    "FIN-17",
                    f"documents?name=travel-{i}.txt",
                    content="差旅交通費核銷需附發票。主管審核後交財務部。".encode(),
                )
                assert r.json()["version"] == 1

            rows.append(
                phase(base, "P20 ingest", 8, list(range(args.documents)), publish)
            )
            with httpx.Client(
                base_url=base, timeout=120, trust_env=False
            ) as runtime.client:
                for i in range(1, 4):
                    call(
                        "FIN-17",
                        f"documents/{i}/1/index",
                        {"action": "semantic" if args.embedding else "keyword"},
                    )
                    key = call(
                        "FIN-17",
                        "requests",
                        dict(
                            doc=i, version=1, purpose="核對內容", nonce=f"release-{i}"
                        ),
                    ).json()["id"]
                    call("MGR-02", f"requests/{key}/decision", dict(approve=True))
                    assert (
                        call("FIN-17", f"requests/{key}/transfer", {}).content
                        == "差旅交通費核銷需附發票。主管審核後交財務部。".encode()
                    )
                flow = call(
                    "FIN-17",
                    "flows",
                    dict(
                        name="Review",
                        level="L2",
                        match="review",
                        otherwise="deny",
                        find="財務部",
                        replacement="會計部",
                    ),
                ).json()["id"]

            def organize(i):
                call(
                    "FIN-17",
                    "library",
                    dict(action="move", ids=[i], folder="Finance/Travel"),
                )
                call("FIN-17", "library", dict(action="move", ids=[i], folder=""))

            def question(i):
                answer = call(
                    "FIN-17", "answers", dict(question="差旅核銷要附什麼？")
                ).json()
                assert any("發票" in c["quote"] for c in answer["citations"])
                if args.model:
                    assert answer["mode"] == "ollama"

            def workflow(i):
                task = call("FIN-17", f"flows/{flow}/{i}/1", {}).json()
                assert task["state"] == "review"
                assert (
                    call("MGR-02", f"inbox/{task['id']}", {"approve": False}).json()[
                        "state"
                    ]
                    == "cancelled"
                )

            def risk(i):
                assert call("SOC-04", "behavior").json()[0]["downloads"] == 3

            def delegation(i):
                call("MGR-02", "delegations", dict(agent="FIN-18", hours=1))
                call("MGR-02", "delegations", dict(agent="FIN-18", hours=0))

            def health(i):
                assert call("SOC-04", "health").json()["ok"]

            for name, fn in [
                ("P12 organize", organize),
                ("P13 answers", question),
                ("P14 policy", workflow),
                ("P15 behavior", risk),
                ("P16 delegation", delegation),
                ("P18 health", health),
            ]:
                for n in [1, 2] if fn == question else [1, 4, 8]:
                    rows.append(
                        phase(
                            base,
                            name,
                            n,
                            list(range(1, 5 if fn == question else 17)),
                            fn,
                        )
                    )

            def mixed(i):
                if i % 3 == 0:
                    assert (
                        len(call("FIN-17", "workspace").json()["documents"])
                        == args.documents
                    )
                elif i % 3 == 1:
                    assert (
                        len(
                            call(
                                "FIN-17",
                                "search",
                                {"question": "travel", "use_model": False},
                            ).json()["hits"]
                        )
                        == args.documents
                    )
                else:
                    health(i)

            start = time.monotonic()
            while time.monotonic() - start < args.seconds:
                rows.append(phase(base, "P20 mixed", 6, list(range(24)), mixed))
                time.sleep(1)
            elapsed = time.monotonic() - start
        finally:
            server.should_exit = True
            thread.join(70)
            app.state.ledger.engine.dispose()
    payload = dict(
        at=datetime.now(timezone.utc).isoformat(),
        platform=platform.system(),
        arch=platform.machine(),
        seconds=round(elapsed, 2),
        settings=vars(args),
        rows=rows,
    )
    dest = "release" if args.model else "release-core"
    if args.documents >= 4096:
        dest = f"capacity-{args.documents}"
    Path(f"docs/performance/{dest}.json").write_text(
        json.dumps(payload, indent=2) + "\n"
    )
    if any(r["errors"] for r in rows):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
