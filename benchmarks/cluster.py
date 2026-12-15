"""Run inside a disposable acceptance stack, never on a live tenant."""

import json
import os
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from uuid import uuid4

import httpx
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from sqlalchemy import create_engine, func, select, update

from enterprise.archive import export, fetch, recover, replicate
from enterprise.ledger import Ledger, Rejected, docs, events, files, jobs
from enterprise import security
from enterprise.storage import Bucket

base = "http://127.0.0.1:8093/api/"


def session(user):
    from enterprise.passwords import operator_ledger, manage
    from enterprise.desktop import ACCOUNTS
    import secrets

    if user not in sessions:
        ledger = operator_ledger()
        password = secrets.token_urlsafe(24)
        manage(ledger, user, password=password, role=ACCOUNTS[user][1], unit="finance")
        ledger.engine.dispose()
        client = httpx.Client(base_url=base, headers={"X-TraceCase": "1"}, timeout=20)
        client.post(
            "auth/login", json=dict(username=user, password=password)
        ).raise_for_status()
        sessions[user] = client
    return sessions[user]


sessions = {}

engine = create_engine(os.environ["TRACECASE_DATABASE_URL"])
bucket = Bucket(os.environ["TRACECASE_BUCKET"])
key = Ed25519PrivateKey.from_private_bytes(
    Path("data/gateway/signing.key").read_bytes()
)


def post(route, user="FIN-17", **kwargs):
    r = session(user).post(
        route,
        timeout=20,
        **kwargs,
    )
    r.raise_for_status()
    return r.json()


def prepare():
    with engine.connect() as db:
        if db.scalar(select(func.count()).select_from(docs)):
            raise ValueError("requires fresh stack")
    for i in range(8):
        post(f"documents?name=stage-{i}.txt", content=b"salary new edition")
    # Exercise the signed case path as well as raw object recovery.
    post("requests", json=dict(doc=1, version=1, purpose="test", nonce="acceptance-1"))
    post("requests/1/decision", "MGR-02", json={"approve": True})
    r = session("FIN-17").post(
        "requests/1/transfer",
        json={},
    )
    assert r.content == b"salary new edition"
    for _ in range(100):
        with engine.connect() as db:
            alert = db.scalar(
                select(events.c.id).where(events.c.kind == "transfer.completed")
            )
        if alert:
            break
        time.sleep(0.05)
    assert alert
    for i, (actor, action) in enumerate(
        [("SOC-04", "open"), ("SOC-04", "submit"), ("AUD-01", "close")]
    ):
        post(
            f"cases/{alert}",
            actor,
            json=dict(
                action=action,
                note="checked",
                revision=i,
                query={"group": "complete"} if i == 1 else None,
            ),
        )
    post("documents/1/1/edits", json=dict(find="new", replacement="verified"))
    for _ in range(200):
        with engine.connect() as db:
            if db.scalar(select(jobs.c.state)) == "running":
                return
        time.sleep(0.05)
    raise TimeoutError("worker did not claim the job")


def run():
    # The shell stopped both workers after the first claim. Advance the lease clock only.
    with engine.begin() as db:
        result = db.execute(
            update(jobs)
            .where(jobs.c.state == "running")
            .values(started=int(time.time()) - 181)
        )
        assert result.rowcount == 1
    for i in range(2, 9):
        post(f"documents/{i}/1/edits", json=dict(find="new", replacement="verified"))


def check():
    for _ in range(120):
        with engine.connect() as db:
            if (
                db.scalar(
                    select(func.count())
                    .select_from(jobs)
                    .where(jobs.c.state == "completed")
                )
                == 8
            ):
                break
        time.sleep(1)
    with engine.connect() as db:
        assert db.scalar(select(func.count()).select_from(files)) == 16
        assert (
            db.scalar(
                select(func.count())
                .select_from(events)
                .where(events.c.kind == "edit.retry")
            )
            == 1
        )
        durations = [
            (r.finished - r.started) * 1000 for r in db.execute(select(jobs)).mappings()
        ]
    stats = {
        "worker_ms": durations,
        "worker_nodes": 2,
        "recovered_claims": 1,
        "versions": 16,
    }

    def metrics(i):
        start = time.monotonic()
        result = httpx.get(
            "http://127.0.0.1:8093/metrics",
            headers={
                "Authorization": "Bearer " + os.environ["TRACECASE_METRICS_TOKEN"]
            },
        )
        assert "tracecase_jobs" in result.text and result.status_code == 200
        return round((time.monotonic() - start) * 1000, 2)

    with ThreadPoolExecutor(4) as pool:
        stats["metrics_ms"] = list(pool.map(metrics, range(32)))

    held = post(
        "security/holds", "SOC-04", json=dict(doc=1, version=2, reason="integrity")
    )
    assert held["state"] == "held"

    def drill(i):
        start = time.monotonic()
        ident = uuid4().hex[:10]
        archive_name = "vault-" + ident
        destination_name = "recovery-" + ident
        bucket.client.create_bucket(
            Bucket=archive_name, ObjectLockEnabledForBucket=True
        )
        bucket.client.create_bucket(Bucket=destination_name)
        remote = Bucket(archive_name)
        dest = Bucket(destination_name)
        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / "backup"
            downloaded = Path(tmp) / "download"
            assert export(engine, bucket, output, key)["versions"] == 16
            prefix = replicate(output, remote, key, 30)
            for item in ("snapshot.db", "manifest.json", "retention.json"):
                policy = remote.client.get_object_retention(
                    Bucket=archive_name, Key=prefix + item
                )["Retention"]
                assert policy["Mode"] == "GOVERNANCE"
                assert policy["RetainUntilDate"].timestamp() > time.time() + 29 * 86400
            fetch(remote, prefix, downloaded, key.public_key())
            with engine.connect().execution_options(isolation_level="AUTOCOMMIT") as db:
                db.exec_driver_sql("CREATE DATABASE recovered_" + ident)
            url = engine.url.set(database="recovered_" + ident)
            target = create_engine(url)
            assert recover(downloaded, target, dest, key.public_key()) == 16
            restored = Ledger(url.render_as_string(hide_password=False), dest)
            with restored.engine.connect() as db:
                for doc in range(1, 9):
                    assert restored.read_version(db, doc, 2) == (
                        b"salary verified edition",
                        None,
                    )
            # Object verification must not silently re-enable employee access.
            try:
                restored.preview("FIN-17", 1, 2)
            except Rejected as exc:
                assert exc.status == 403
            else:
                raise AssertionError("restored hold was not enforced")
            with restored.engine.connect() as db:
                assert security.active(db, 1) == held["id"]
                assert db.scalar(
                    select(security.decisions.c.id).where(
                        security.decisions.c.route == "/api/security/holds"
                    )
                )
            security.release(
                restored, "AUD-01", held["id"], security.Release(resolution="verified")
            )
            assert restored.preview("FIN-17", 1, 2)["lines"]
            assert restored.publish("FIN-17", "post.txt", b"next")["doc"] == 9
            restored.engine.dispose()
            target.dispose()
        return round((time.monotonic() - start) * 1000, 2)

    with ThreadPoolExecutor(2) as pool:
        stats["recovery_ms"] = list(pool.map(drill, range(4)))
    stats["verified_restored_holds"] = len(stats["recovery_ms"])
    print(json.dumps(stats, indent=2))


if __name__ == "__main__":
    if os.getenv("TC_DISPOSABLE") != "yes":
        raise RuntimeError("Only for isolated acceptance runs")
    {"prepare": prepare, "run": run, "check": check}[sys.argv[1]]()
