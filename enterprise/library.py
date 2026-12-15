"""Owner-only filing and comparison. Batches acquire document locks in ID order."""

import time
from typing import Literal

from pydantic import BaseModel, Field
from sqlalchemy import delete, select, update

from .ledger import (
    Rejected,
    docs,
    document,
    files,
    filing,
    grants,
    index,
    jobs,
    record,
    requests,
    scans,
)


class Batch(BaseModel):
    ids: list[int] = Field(min_length=1, max_length=50)
    action: Literal["move", "lock", "unlock", "trash", "restore"]
    folder: str = Field(default="", max_length=96)


def recycle(ledger, user):
    with ledger.engine.connect() as db:
        return [
            dict(r)
            for r in db.execute(
                select(docs, filing.c.folder)
                .join(filing)
                .where(docs.c.owner == user, filing.c.trashed.is_(True))
            ).mappings()
        ]


def change(ledger, user, batch):
    folder = batch.folder.strip()
    if folder and (
        not folder.isprintable()
        or any(s.strip() in ("", ".", "..") for s in folder.split("/"))
    ):
        raise Rejected("資料夾路徑無效", 422)
    ids = sorted(set(batch.ids))
    action = batch.action
    with ledger.write() as db:
        for doc in ids:
            row = document(db, doc, include_trash=True)
            if row.owner != user:
                raise Rejected("只能整理本人文件", 403)
            status = (
                db.execute(select(filing).where(filing.c.doc == doc)).mappings().first()
            )
            state = (
                dict(status)
                if status
                else dict(doc=doc, folder="", locked=False, trashed=False)
            )
            if state["trashed"] != (action == "restore"):
                raise Rejected("回收狀態已變更")
            if state["locked"] and action not in ("lock", "unlock"):
                raise Rejected("請先解除文件鎖定")
            if action == "move":
                state["folder"] = folder
            elif action in ("lock", "unlock"):
                state["locked"] = action == "lock"
            else:
                state["trashed"] = action == "trash"
                if action == "trash":
                    if db.scalar(
                        select(jobs.c.id).where(
                            jobs.c.doc == doc, jobs.c.state == "running"
                        )
                    ):
                        raise Rejected("編輯執行中")
                    for table in (index, grants):
                        db.execute(delete(table).where(table.c.doc == doc))
                    for req in db.scalars(
                        select(requests.c.id).where(
                            requests.c.doc == doc,
                            requests.c.status.in_(["approved", "pending"]),
                        )
                    ):
                        db.execute(
                            update(requests)
                            .where(requests.c.id == req)
                            .values(status="invalidated")
                        )
                        record(
                            db,
                            user,
                            "approval.invalidated",
                            doc,
                            row.version,
                            req,
                            reason="trashed",
                        )
                    db.execute(
                        update(jobs)
                        .where(
                            jobs.c.doc == doc, jobs.c.state.in_(["queued", "review"])
                        )
                        .values(
                            state="cancelled",
                            result="回收",
                            params={},
                            finished=int(time.time()),
                        )
                    )
            db.execute(delete(filing).where(filing.c.doc == doc))
            db.execute(filing.insert().values(**state))
            record(db, user, "library." + action, doc, row.version)
            if action == "move" and folder and (not status or status.folder != folder):
                from .workflows import trigger

                trigger(db, user, doc, row.version, "folder", folder)
            elif action == "restore" or (
                action == "unlock" and status and status.locked
            ):
                from .workflows import trigger

                trigger(db, user, doc, row.version, action)
    return dict(ids=ids, action=action)


def compare(ledger, user, doc, left, right):
    with ledger.write() as db:
        row = document(db, doc)
        if row.owner != user:
            raise Rejected("非文件擁有者", 403)
        versions = []
        for v in [left, right]:
            data = (
                db.execute(
                    select(files.c.digest, files.c.size, scans.c.result)
                    .outerjoin(
                        scans,
                        (scans.c.doc == files.c.doc)
                        & (scans.c.version == files.c.version),
                    )
                    .where(files.c.doc == doc, files.c.version == v)
                )
                .mappings()
                .first()
            )
            if not data:
                raise Rejected("版本不存在", 404)
            versions.append(dict(version=v, **data))
        diffs = []
        if (
            row.name.lower().endswith((".txt", ".csv"))
            and max(v["size"] for v in versions) <= 262144
        ):
            lines = []
            for v in [left, right]:
                body, reason = ledger.read_version(db, doc, v)
                if reason:
                    raise Rejected("內容驗證失敗")
                lines.append(body.decode("utf-8-sig").splitlines())
            from itertools import zip_longest

            diffs = [i for i, (a, b) in enumerate(zip_longest(*lines), 1) if a != b]
        record(db, user, "library.compared", doc, right, reason=str(left))
        return dict(
            versions=versions,
            changed=versions[0]["digest"] != versions[1]["digest"],
            lines=diffs[:100],
            count=len(diffs),
        )
