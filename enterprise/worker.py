"""Redis dispatch with PostgreSQL as durable source and fencing at publication."""

import logging
import os
import time
from pathlib import Path

from redis import Redis, RedisError
from sqlalchemy import select, update

from .identity import Directory
from .jobs import Scheduler
from .ledger import Ledger, jobs, record
from .storage import Bucket


class Dispatcher:
    def __init__(self, ledger, url):
        self.ledger = ledger
        self.client = Redis.from_url(url, socket_connect_timeout=2, socket_timeout=3)
        self.queue = "tc:pending"

    def sync(self):
        now = int(time.time())
        with self.ledger.write() as db:
            expired = db.execute(
                select(jobs)
                .where(jobs.c.state == "running", jobs.c.started < now - 180)
                .with_for_update(skip_locked=True)
            ).mappings()
            for job in expired:
                retry(db, job, "工作節點逾時")
            ids = db.scalars(
                select(jobs.c.id)
                .where(jobs.c.state == "queued", jobs.c.due <= now)
                .order_by(jobs.c.due, jobs.c.id)
                .limit(500)
            ).all()
        if ids:
            self.client.zadd(self.queue, {key: key for key in ids}, nx=True)

    def take(self):
        item = self.client.bzpopmin(self.queue, timeout=1)
        return int(item[1]) if item else None


def retry(db, row, reason):
    attempts = row.params.get("attempt", 0)
    state = "queued" if attempts < 3 else "failed"
    db.execute(
        update(jobs)
        .where(jobs.c.id == row.id)
        .values(
            params=row.params if state == "queued" else {},
            state=state,
            due=int(time.time()) + 2**attempts,
            finished=None if state == "queued" else int(time.time()),
            result=reason,
        )
    )
    record(
        db,
        row.actor,
        "edit.retry" if state == "queued" else "edit.failed",
        row.doc,
        row.version,
        reason=str(row.id),
    )


def main():
    from .passwords import PasswordDirectory

    directory = (
        Directory(Path(os.environ["TRACECASE_DIRECTORY"]))
        if os.getenv("TRACECASE_DIRECTORY")
        else PasswordDirectory()
    )
    bucket = (
        Bucket(os.environ["TRACECASE_BUCKET"])
        if os.getenv("TRACECASE_BUCKET")
        else None
    )
    from .deployment import validate

    validate(
        directory=directory,
        url=os.environ["TRACECASE_DATABASE_URL"],
        bucket=bucket,
        worker=True,
    )
    ledger = Ledger(
        os.environ["TRACECASE_DATABASE_URL"],
        bucket,
        directory.units if directory else None,
    )
    if directory:
        directory.bind(ledger)
    dispatcher = Dispatcher(ledger, os.environ["TRACECASE_REDIS"])
    scheduler = Scheduler(ledger, directory.roles, directory)
    while True:
        try:
            key = dispatcher.take()
            if key:
                scheduler.tick(key)
        except (RedisError, ValueError):
            time.sleep(2)
        except Exception:
            logging.error("Worker could not claim job")
            time.sleep(2)


if __name__ == "__main__":
    main()
