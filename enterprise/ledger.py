"""Single-organization document operations. State changes and their evidence share a transaction."""

import hashlib
from contextlib import contextmanager
from datetime import datetime, timezone
import time

from sqlalchemy import (
    Column,
    ForeignKey,
    Integer,
    LargeBinary,
    MetaData,
    String,
    Table,
    UniqueConstraint,
    create_engine,
    select,
    update,
)

meta = MetaData()
docs = Table(
    "tc_documents",
    meta,
    Column("id", Integer, primary_key=True),
    Column("owner", String, nullable=False),
    Column("name", String, nullable=False),
    Column("version", Integer, nullable=False),
)
files = Table(
    "tc_versions",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("digest", String, nullable=False),
    Column("size", Integer, nullable=False),
    Column("body", LargeBinary, nullable=False),
)
requests = Table(
    "tc_requests",
    meta,
    Column("id", Integer, primary_key=True),
    Column("doc", ForeignKey(docs.c.id), nullable=False),
    Column("version", Integer, nullable=False),
    Column("owner", String, nullable=False),
    Column("purpose", String, nullable=False),
    Column("status", String, nullable=False),
    Column("approver", String),
    Column("expires", Integer),
    Column("nonce", String, nullable=False),
    UniqueConstraint("owner", "nonce"),
)
events = Table(
    "tc_events",
    meta,
    Column("id", Integer, primary_key=True),
    Column("at", String, nullable=False),
    Column("actor", String, nullable=False),
    Column("kind", String, nullable=False),
    Column("doc", Integer, nullable=False),
    Column("version", Integer, nullable=False),
    Column("ticket", Integer),
    Column("bytes", Integer),
    Column("reason", String),
)
TTL = 900


class Rejected(Exception):
    def __init__(self, message, status=409):
        super().__init__(message)
        self.status = status


def record(db, user, kind, doc, version, ticket=None, size=None, reason=None):
    db.execute(
        events.insert().values(
            at=datetime.now(timezone.utc).isoformat(),
            actor=user,
            kind=kind,
            doc=doc,
            version=version,
            ticket=ticket,
            bytes=size,
            reason=reason,
        )
    )


def document(db, doc):
    row = (
        db.execute(select(docs).where(docs.c.id == doc).with_for_update())
        .mappings()
        .first()
    )
    if not row:
        raise Rejected("找不到文件", 404)
    return row


def ticket(db, key):
    req = db.execute(select(requests).where(requests.c.id == key)).mappings().first()
    if not req:
        raise Rejected("找不到申請", 404)
    # Always lock document before request, including during publication of a new version.
    doc = document(db, req.doc)
    req = (
        db.execute(select(requests).where(requests.c.id == key).with_for_update())
        .mappings()
        .one()
    )
    return doc, req


class Ledger:
    def __init__(self, url):
        self.engine = create_engine(
            url, connect_args={"timeout": 15} if url.startswith("sqlite") else {}
        )
        meta.create_all(self.engine)

    @contextmanager
    def write(self):
        with self.engine.begin() as db:
            if db.dialect.name == "sqlite":
                db.exec_driver_sql("BEGIN IMMEDIATE")
            yield db

    def publish(self, user, name, body, doc=None, base=None):
        digest = hashlib.sha256(body).hexdigest()
        with self.write() as db:
            if doc is None:
                version = 1
                doc = db.execute(
                    docs.insert().values(owner=user, name=name, version=1)
                ).inserted_primary_key[0]
            else:
                row = document(db, doc)
                if row.owner != user:
                    raise Rejected("非文件擁有者", 403)
                if base != row.version or row.name != name:
                    raise Rejected("版本已更新或檔名不符，請重新整理")
                version = row.version + 1
                db.execute(update(docs).where(docs.c.id == doc).values(version=version))
                old = (
                    db.execute(
                        select(requests).where(
                            requests.c.doc == doc,
                            requests.c.status.in_(["pending", "approved"]),
                        )
                    )
                    .mappings()
                    .all()
                )
                for req in old:
                    db.execute(
                        update(requests)
                        .where(requests.c.id == req.id)
                        .values(status="invalidated")
                    )
                    record(
                        db,
                        user,
                        "approval.invalidated",
                        doc,
                        req.version,
                        req.id,
                        reason="version_changed",
                    )
            db.execute(
                files.insert().values(
                    doc=doc, version=version, digest=digest, body=body, size=len(body)
                )
            )
            record(db, user, "version.published", doc, version, size=len(body))
            return dict(doc=doc, version=version, digest=digest)

    def request(self, user, doc, version, purpose, nonce):
        with self.write() as db:
            row = document(db, doc)
            if row.owner != user:
                raise Rejected("無權申請此文件", 403)
            prior = (
                db.execute(
                    select(requests).where(
                        requests.c.owner == user, requests.c.nonce == nonce
                    )
                )
                .mappings()
                .first()
            )
            if prior:
                if (prior.doc, prior.version, prior.purpose) != (doc, version, purpose):
                    raise Rejected("申請識別碼已用於不同內容")
                return {"id": prior.id}
            if row.version != version:
                raise Rejected("文件版本已變更")
            key = db.execute(
                requests.insert().values(
                    doc=doc,
                    version=version,
                    owner=user,
                    purpose=purpose,
                    nonce=nonce,
                    status="pending",
                )
            ).inserted_primary_key[0]
            record(db, user, "download.requested", doc, version, key)
            return {"id": key}

    def decide(self, user, key, approve):
        with self.write() as db:
            doc, r = ticket(db, key)
            if r.owner == user:
                raise Rejected("不可自批", 403)
            if r.status != "pending" or r.version != doc.version:
                raise Rejected("申請非待審狀態或版本已變更")
            status = "approved" if approve else "denied"
            db.execute(
                update(requests)
                .where(requests.c.id == key)
                .values(
                    approver=user,
                    status=status,
                    expires=int(time.time()) + TTL if approve else None,
                )
            )
            record(db, user, "approval." + status, r.doc, r.version, key)
            return {"status": status}

    def reserve(self, user, key):
        with self.write() as db:
            doc, r = ticket(db, key)
            reason = None
            if r.owner != user:
                reason = "wrong_owner"
            elif r.status != "approved" or r.version != doc.version:
                reason = "not_approved"
            elif r.expires <= time.time():
                reason = "expired"
                db.execute(
                    update(requests)
                    .where(requests.c.id == key)
                    .values(status="expired")
                )
            else:
                data = (
                    db.execute(
                        select(files).where(
                            files.c.doc == r.doc, files.c.version == r.version
                        )
                    )
                    .mappings()
                    .one()
                )
                if hashlib.sha256(data.body).hexdigest() != data.digest:
                    reason = "integrity_error"
                else:
                    db.execute(
                        update(requests)
                        .where(requests.c.id == key)
                        .values(status="streaming")
                    )
                    record(db, user, "transfer.started", r.doc, r.version, key)
                    return doc.name, data.body
            record(db, user, "access.denied", r.doc, r.version, key, reason=reason)
        # Persist refusal before returning the error.
        raise Rejected("下載遭拒，請檢查申請狀態、版本及效期", 403)

    def finish(self, user, key, status, size):
        with self.write() as db:
            _, r = ticket(db, key)
            if (
                r.status != "streaming"
                or r.owner != user
                or status not in ("completed", "interrupted")
            ):
                raise Rejected("無效傳輸狀態")
            db.execute(
                update(requests).where(requests.c.id == key).values(status=status)
            )
            record(db, user, "transfer." + status, r.doc, r.version, key, size=size)

    def recover(self):
        # Single process only. Never infer completed delivery from a missing terminal event.
        with self.write() as db:
            for r in (
                db.execute(select(requests).where(requests.c.status == "streaming"))
                .mappings()
                .all()
            ):
                db.execute(
                    update(requests)
                    .where(requests.c.id == r.id)
                    .values(status="unknown")
                )
                record(
                    db,
                    "system",
                    "transfer.unknown",
                    r.doc,
                    r.version,
                    r.id,
                    reason="restart",
                )

    def view(self, user, role):
        d = select(docs, files.c.size, files.c.digest).join(
            files, (files.c.doc == docs.c.id) & (files.c.version == docs.c.version)
        )
        r = select(requests)
        if role == "employee":
            d = d.where(docs.c.owner == user)
            r = r.where(requests.c.owner == user)
        with self.engine.connect() as db:
            documents = [
                dict(row) for row in db.execute(d.order_by(docs.c.id.desc())).mappings()
            ]
            applications = []
            for row in db.execute(r.order_by(requests.c.id.desc())).mappings():
                item = dict(row)
                del item["nonce"]
                if role == "analyst":
                    del item["purpose"]
                if item["status"] == "approved" and item["expires"] <= time.time():
                    item["status"] = "expired"
                applications.append(item)
            return dict(
                user=user, role=role, documents=documents, requests=applications
            )

    def evidence(self, key):
        with self.engine.connect() as db:
            rows = [
                dict(e)
                for e in db.execute(
                    select(events).where(events.c.ticket == key).order_by(events.c.id)
                ).mappings()
            ]
            if not rows:
                raise Rejected("找不到證據", 404)
            first = rows[0]
            published = (
                db.execute(
                    select(events).where(
                        events.c.doc == first["doc"],
                        events.c.version == first["version"],
                        events.c.kind == "version.published",
                    )
                )
                .mappings()
                .one()
            )
            return [dict(published), *rows]
