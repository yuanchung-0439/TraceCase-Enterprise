"""Measure password login and document flow APIs on temporary synthetic accounts."""

import json
import platform
import secrets
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

from fastapi.testclient import TestClient

from enterprise.passwords import manage
from enterprise.server import make_app
from .governance import phase


def run():
    result = dict(
        utc=datetime.now(timezone.utc).isoformat(),
        python=platform.python_version(),
        platform=platform.platform(),
        database="SQLite",
        transport="TestClient",
    )
    with TemporaryDirectory() as tmp:
        app = make_app("sqlite:///" + tmp + "/workflow.db")
        ledger = app.state.ledger
        clients = []
        passwords = {}
        for i in range(4):
            name = f"user-{i}"
            passwords[name] = secrets.token_urlsafe(24)
            manage(
                ledger, name, role="employee", unit="finance", password=passwords[name]
            )
            clients.append(
                TestClient(
                    app, base_url="http://localhost/api/", headers={"X-TraceCase": "1"}
                )
            )

        def login(i):
            name = f"user-{i % 4}"
            return (
                clients[i % 4]
                .post(
                    "auth/login", json={"username": name, "password": passwords[name]}
                )
                .json()["user"]
                == name
            )

        result["login"] = phase(login, 20, 2)
        result["workspace"] = phase(
            lambda i: clients[i % 4].get("workspace").json()["user"] == f"user-{i % 4}",
            100,
            4,
        )
        paths = []
        for client in clients:
            doc = client.post("documents?name=record.txt", content=b" draft  ").json()[
                "doc"
            ]
            flow = client.post(
                "flows",
                json=dict(
                    name="monthly",
                    level="L1",
                    match="review",
                    otherwise="deny",
                    steps=[
                        dict(op="trim"),
                        dict(op="replace", find="draft", value="final"),
                        dict(op="append", value="finance"),
                    ],
                ),
            ).json()["id"]
            paths.append(f"flows/{flow}/{doc}/1")

        def preview(i):
            plan = clients[i % 4].post(paths[i % 4] + "/preview", json={}).json()
            return (
                plan["route"] == "review"
                and plan["size"] == 13
                and all(c["changed"] for c in plan["changes"])
            )

        result["preview"] = phase(preview, 80, 4)
        result["isolation"] = phase(
            lambda i: (
                clients[i % 4]
                .post(paths[(i + 1) % 4] + "/preview", json={})
                .status_code
                == 403
            ),
            40,
            4,
        )
        for c in clients:
            c.post("auth/logout", json={}).raise_for_status()
            c.close()
        ledger.engine.dispose()
    Path("docs/performance/workflows.json").write_text(
        json.dumps(result, indent=2) + "\n"
    )


if __name__ == "__main__":
    run()
