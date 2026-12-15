"""Measure the intake and blind review path with synthetic in-process requests."""

import json
import platform
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

from fastapi.testclient import TestClient
from enterprise.server import make_app
from .governance import phase


def run():
    with TemporaryDirectory() as tmp:
        app = make_app("sqlite:///" + tmp + "/drive.db", demo=True)
        with TestClient(app, base_url="http://localhost/api/") as client:

            def api(route, actor="FIN-17", **kwargs):
                result = client.request(
                    "POST" if kwargs else "GET",
                    route,
                    headers={"Authorization": "Bearer " + actor},
                    **kwargs,
                )
                result.raise_for_status()
                return result.json()

            def file(i, level):
                return api(
                    f"documents?name=guide-{i}.txt&grade={level}",
                    content=b"quarterly travel report",
                )

            uploads = phase(lambda i: file(i, "L2")["state"] == "released", 24, 4)
            reading = phase(
                lambda i: "travel" in api(f"documents/{i % 24 + 1}/1/reader")["text"],
                80,
                4,
            )
            pending = phase(lambda i: file(i, "L5")["state"] == "pending", 20, 4)

            def review(who, expected):
                inbox = [r for r in api("drive", who)["receipts"] if r["canReview"]]
                assert len(inbox) == 20

                def approve(i):
                    r = inbox[i]
                    path = "drive/receipts/" + str(r["id"])
                    return (
                        api(
                            path,
                            who,
                            json=dict(
                                action="approve",
                                reason="business" if who == "MGR-02" else "verified",
                                fingerprint=r["fingerprint"],
                            ),
                        )["state"]
                        == expected
                    )

                return phase(approve, len(inbox), 4)

            first = review("MGR-02", "pending")
            second = review("AUD-01", "released")
            archive = phase(
                lambda i: (
                    "signature" in api(f"drive/receipts/{i % 44 + 1}/report", "SOC-04")
                ),
                40,
                4,
            )
            data = b"X" * (9 * 1024**2)
            large = phase(
                lambda i: (
                    api(f"documents?name=raw-{i}.bin", content=data)["state"]
                    == "pending"
                ),
                6,
                2,
            )
            assert len(api("workspace")["documents"]) == 44
            assert not api("drive", "FIN-18")["receipts"]
        app.state.ledger.engine.dispose()
    return dict(
        at=datetime.now(timezone.utc).isoformat(),
        python=platform.python_version(),
        os=platform.system(),
        database="SQLite",
        transport="TestClient",
        external_services=False,
        phases=dict(
            upload=uploads,
            reader=reading,
            quarantine=pending,
            manager=first,
            reviewer=second,
            receipt=archive,
            large_9MiB=large,
        ),
    )


if __name__ == "__main__":
    report = json.dumps(run(), indent=2)
    Path("docs/performance/drive.json").write_text(report + "\n")
    print(report)
