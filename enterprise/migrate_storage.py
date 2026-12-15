"""Move legacy desktop objects into their classified buckets without changing versions."""

import argparse
import hashlib
import os

from sqlalchemy import select, update
from .ledger import Ledger, files, scans, record
from .storage import Bucket, ZONES


def migrate(ledger, apply=False):
    bucket = ledger.bucket
    if (
        not bucket
        or bucket.separate
        or any(t == bucket.name for _, t in bucket.routes.values())
    ):
        raise ValueError("此工具僅供桌面分桶升級")
    with ledger.engine.connect() as db:
        refs = db.execute(
            select(scans.c.doc, scans.c.version).where(
                scans.c.object_key.like("versions/%")
            )
        ).all()
    moved = 0
    for doc, version in refs:
        with ledger.write() as db:
            row = (
                db.execute(
                    select(
                        scans.c.result, scans.c.object_key, files.c.size, files.c.digest
                    )
                    .join_from(
                        scans,
                        files,
                        (files.c.doc == scans.c.doc)
                        & (files.c.version == scans.c.version),
                    )
                    .where(scans.c.doc == doc, scans.c.version == version)
                    .with_for_update()
                )
                .mappings()
                .one()
            )
            old = row.object_key
            if not (old or "").startswith("versions/"):
                continue
            zone = row.result.get("level")
            if zone not in ZONES or zone == "Q":
                raise ValueError("舊版本缺少正式分級")
            data = bucket.read(old, row.size)
            if len(data) != row.size or hashlib.sha256(data).hexdigest() != row.digest:
                raise ValueError("原始物件未通過校驗")
            if not apply:
                continue
            pointer = bucket.put(data, zone)
            if bucket.read(pointer, row.size) != data:
                raise ValueError("目的分區未通過校驗")
            db.execute(
                update(scans)
                .where(scans.c.doc == doc, scans.c.version == version)
                .values(object_key=pointer)
            )
            record(db, "system", "storage.migrated", doc, version, reason=zone)
        with ledger.engine.connect() as db:
            if not db.scalar(
                select(scans.c.doc).where(scans.c.object_key == old).limit(1)
            ):
                bucket.remove(old)
        moved += 1
    return {"legacy": len(refs), "moved": moved}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--apply",
        action="store_true",
        help="move verified objects after a complete offline backup",
    )
    args = parser.parse_args()
    ledger = Ledger(
        os.environ["TRACECASE_DATABASE_URL"], Bucket(os.environ["TRACECASE_BUCKET"])
    )
    try:
        print(migrate(ledger, args.apply))
    finally:
        ledger.engine.dispose()


if __name__ == "__main__":
    main()
