"""Drain approved workflow event notifications from a transactional outbox."""

import os
import time
from urllib.parse import urlsplit

import httpx
from sqlalchemy import create_engine, select, update

from .ledger import deliveries, jobs, record, Rejected
from .workflow_graph import digest, require


def endpoint(channel):
    url = os.getenv("TRACECASE_CONNECTOR_" + channel, "")
    try:
        parsed = urlsplit(url)
        valid = (
            parsed.scheme == "https"
            and parsed.hostname
            and not parsed.username
            and not parsed.password
            and not parsed.fragment
            and not parsed.query
            and parsed.port in (443, None)
        )
    except ValueError:
        valid = False
    require(valid, "管理者尚未啟用此 HTTPS 連接器", 403)
    return url


def send_one(engine):
    now = int(time.time())
    t = deliveries.c
    with engine.begin() as db:
        row = (
            db.execute(
                select(deliveries, jobs.c.doc, jobs.c.version)
                .join(jobs)
                .where(t.state == "pending", t.due <= now)
                .order_by(t.due, t.job)
                .limit(1)
                .with_for_update(skip_locked=True)
            )
            .mappings()
            .first()
        )
        if not row:
            return False
        if row.attempt >= 3:
            db.execute(
                update(deliveries).where(t.job == row.job).values(state="unknown")
            )
            record(
                db,
                "system",
                "workflow.delivery.unknown",
                row.doc,
                row.version,
                reason=str(row.job),
            )
            return True
        attempt = row.attempt + 1
        claimed = db.execute(
            update(deliveries)
            .where(
                t.job == row.job,
                t.state == "pending",
                t.attempt == row.attempt,
                t.due <= now,
            )
            .values(attempt=attempt, due=now + 90)
        )
        if not claimed.rowcount:
            return False
    state = "failed"
    try:
        url = endpoint(row.channel)
        require(digest(url) == row.destination, "連接器已變更", 403)
        payload = {
            "event": "workflow.completed",
            "job": row.job,
            "document": row.doc,
            "version": row.version,
        }
        with httpx.Client(timeout=8, trust_env=False, follow_redirects=False) as client:
            with client.stream(
                "POST", url, json=payload, headers={"Idempotency-Key": digest(payload)}
            ) as response:
                response.raise_for_status()
        state = "sent"
    except Rejected:
        state = "cancelled"
    except httpx.HTTPError:
        if attempt < 3:
            state = "pending"
    with engine.begin() as db:
        changed = db.execute(
            update(deliveries)
            .where(t.job == row.job, t.state == "pending", t.attempt == attempt)
            .values(state=state, due=now + attempt * 60)
        )
        if changed.rowcount:
            record(
                db,
                "system",
                "workflow.delivery." + state,
                row.doc,
                row.version,
                reason=str(row.job),
            )
    return True


def main():
    engine = create_engine(os.environ["TRACECASE_DATABASE_URL"])
    try:
        for _ in range(100):
            if not send_one(engine):
                break
    finally:
        engine.dispose()


if __name__ == "__main__":
    main()
