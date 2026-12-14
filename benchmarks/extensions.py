"""P8-P11 isolated benchmark. Run with --embedding bge-m3:latest --flow for the full workload."""

import argparse
import json
import platform
import socket
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
from unittest.mock import patch

import httpx
import uvicorn
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from fastapi.testclient import TestClient

from benchmarks.provider import Issuer
from benchmarks.run import REPORT, call, phase, runtime
from enterprise.backup import backup, restore
from enterprise.server import make_app


def cycle(doc):
    key = call(
        "FIN-17",
        f"documents/{doc}/1/edits",
        dict(find="待更新", replacement="更新日期 {{date}}", repeat="daily", runs=3),
    ).json()["id"]
    start = time.monotonic()
    while time.monotonic() - start < 120:
        rows = call("FIN-17", "edits").json()
        job = next(r for r in rows if r["id"] == key)
        if job["state"] == "completed":
            successor = next(r for r in rows if r["doc"] == doc and r["version"] == 2)
            assert (
                successor["remaining"] == 2 and successor["due"] == job["due"] + 86400
            )
            call("FIN-17", f"edits/{successor['id']}/cancel", {})
            return
        if job["state"] == "failed":
            raise ValueError(job["result"])
        time.sleep(0.25)
    raise TimeoutError()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--embedding")
    parser.add_argument("--flow", action="store_true")
    args = parser.parse_args()
    rows = []
    with TemporaryDirectory() as tmp, socket.socket() as sock:
        root = Path(tmp)
        source = root / "data.db"
        key = Ed25519PrivateKey.generate()
        app = make_app(
            "sqlite:///" + str(source), demo=True, embedding=args.embedding, key=key
        )
        sock.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{sock.getsockname()[1]}"
        server = uvicorn.Server(
            uvicorn.Config(app, log_level="error", access_log=False)
        )
        thread = Thread(target=server.run, kwargs={"sockets": [sock]}, daemon=True)
        thread.start()
        try:
            for _ in range(150):
                if server.started:
                    break
                time.sleep(0.1)
            assert server.started
            scope = "semantic" if args.embedding else "keyword"
            with httpx.Client(
                base_url=base, timeout=90, trust_env=False
            ) as runtime.client:
                for doc in range(1, 17):
                    subject = (
                        "業務部差旅交通費核銷與住宿報帳"
                        if doc == 1
                        else "資料庫備份與伺服器維護"
                    )
                    content = f"部門 {doc} {subject} 待更新".encode()
                    call("FIN-17", f"documents?name={doc}.txt", content=content)
                    call("FIN-17", f"documents/{doc}/1/index", dict(action=scope))

            def search(i):
                q = "員工出差旅費報銷" if args.embedding else "核銷"
                data = call("FIN-17", "search", dict(scope=scope, question=q)).json()
                assert data["hits"] and data["hits"][0]["id"] == 1

            for n in (1, 2, 4):
                rows.append(phase(base, "P8 " + scope, n, list(range(8)), search))
            if args.flow:
                for n, start in [(1, 1), (2, 3), (4, 7)]:
                    rows.append(
                        phase(
                            base,
                            "P9 recurrence",
                            n,
                            list(range(start, start + n * 2)),
                            cycle,
                        )
                    )
            issuer = Issuer(root)
            identity = make_app(
                "sqlite:///" + str(root / "identity.db"), directory=issuer.directory
            )

            def signin(i):
                client = TestClient(
                    identity, base_url="http://localhost", follow_redirects=False
                )
                response = client.get("/api/sso/callback", params=issuer.start(client))
                assert response.status_code == 303
                assert client.get("/api/workspace").json()["user"] == "FIN-17"
                client.post(
                    "/api/sso/logout", headers={"X-TraceCase": "1"}, json={}
                ).raise_for_status()
                assert client.get("/api/workspace").status_code == 401
                client.close()

            with patch(
                "httpx.HTTPTransport.handle_request", side_effect=issuer.respond
            ):
                for n in (1, 4, 8):
                    rows.append(
                        phase(base, "P10 simulated IdP", n, list(range(16)), signin)
                    )
            identity.state.ledger.engine.dispose()
            for n in (1, 4, 8):

                def recovery(i):
                    target = root / f"copy-{n}-{i}"
                    info = backup(source, target, key)
                    assert info["versions"] == (30 if args.flow else 16)
                    assert (
                        restore(target, root / f"db-{n}-{i}", key.public_key()) == info
                    )

                rows.append(
                    phase(base, "P11 backup and restore", n, list(range(16)), recovery)
                )
        finally:
            server.should_exit = True
            thread.join(75)
            app.state.ledger.engine.dispose()
    data = dict(
        at=datetime.now(timezone(timedelta(hours=8))).isoformat(),
        os=platform.system() + " " + platform.release(),
        arch=platform.machine(),
        embedding=args.embedding,
        flow=args.flow,
        rows=rows,
    )
    REPORT.mkdir(parents=True, exist_ok=True)
    (
        REPORT
        / (
            "extensions.json"
            if args.flow and args.embedding
            else "extensions-core.json"
        )
    ).write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n")
    if any(r["errors"] for r in rows):
        raise SystemExit(1)


if __name__ == "__main__":
    main()
