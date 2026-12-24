"""Document containment, model boundary checks and minimal decision evidence."""

import os
import time
from collections import deque
from contextlib import contextmanager
from contextvars import ContextVar
from datetime import datetime, timezone
from threading import BoundedSemaphore, Lock
from typing import Literal
from uuid import uuid4

from pydantic import BaseModel, Field
from sqlalchemy import JSON, Column, Integer, String, Table, delete, select, update

from .ledger import (
    Rejected,
    docs,
    files,
    scans,
    document,
    grants,
    index,
    jobs,
    meta,
    record,
    requests,
)
from . import governance
from engine import dlp

POLICY = "document-3"
ACTIONS = ("allow", "sanitize", "flag", "block")
trace = ContextVar("tracecase_guard_trace", default=None)
decisions = Table(
    "tc_guard_decisions",
    meta,
    Column("id", Integer, primary_key=True),
    Column("request_id", String, unique=True, nullable=False),
    Column("policy", String, nullable=False),
    Column("actor", String, nullable=False),
    Column("at", String, nullable=False),
    Column("route", String, nullable=False),
    Column("action", String, nullable=False, index=True),
    Column("status", Integer, nullable=False),
    Column("steps", JSON, nullable=False),
)
holds = Table(
    "tc_security_holds",
    meta,
    Column("id", Integer, primary_key=True),
    Column("doc", Integer, index=True, nullable=False),
    Column("version", Integer, nullable=False),
    Column("reason", String, nullable=False),
    Column("actor", String, nullable=False),
    Column("at", String, nullable=False),
    Column("released", String),
    Column("reviewer", String),
    Column("resolution", String),
)


class Containment(BaseModel):
    doc: int = Field(gt=0)
    version: int = Field(gt=0)
    reason: Literal["distribution", "integrity", "content"]


class Release(BaseModel):
    resolution: Literal["verified", "false_positive"]


def now():
    return datetime.now(timezone.utc).isoformat()


def start(scope):
    item = {"request_id": uuid4().hex, "steps": []}
    scope["guard"] = item
    return trace.set(item)


def note(stage, action, rule, doc=None, version=None):
    ctx = trace.get()
    if ctx is not None:
        ctx["steps"].append(
            dict(stage=stage, action=action, rule=rule, doc=doc, version=version)
        )


def save(db, scope, status):
    ctx = scope.get("guard")
    if not ctx or (not ctx["steps"] and status not in (401, 403, 429)):
        return
    steps = ctx["steps"]
    if status in (401, 403, 429) and not any(s["action"] == "block" for s in steps):
        steps.append(dict(stage="access", action="block", rule="denied"))
    action = max((step["action"] for step in steps), key=ACTIONS.index)
    db.execute(
        decisions.insert().values(
            request_id=ctx["request_id"],
            steps=steps,
            policy=POLICY + "." + str(ctx.get("revision", 0)),
            at=now(),
            route=scope["route"].path,
            status=status,
            actor=scope.get("actor", "anonymous"),
            action=action,
        )
    )


class Budget:
    """One gateway per library. Bounds do not depend on the external queue."""

    def __init__(self):
        self.limit = int(os.getenv("TRACECASE_MODEL_RPM", "60"))
        self.parallel = int(os.getenv("TRACECASE_MODEL_PARALLEL", "4"))
        if not 1 <= self.limit <= 10000 or not 1 <= self.parallel <= 64:
            raise ValueError("模型資源限制超出範圍")
        self.slots = BoundedSemaphore(self.parallel)
        self.window = {}
        self.lock = Lock()

    @contextmanager
    def use(self, actor, enabled):
        if not enabled:
            yield
            return
        with self.lock:
            t = time.monotonic()
            for name, entries in list(self.window.items()):
                while entries and entries[0] <= t - 60:
                    entries.popleft()
                if not entries:
                    del self.window[name]
            queue = self.window.setdefault(actor, deque())
            if len(queue) >= self.limit or not self.slots.acquire(blocking=False):
                note("runtime", "block", "budget")
                raise Rejected("模型使用量已達上限，請稍後再試", 429)
            queue.append(t)
        try:
            note("runtime", "allow", "budget")
            yield
        finally:
            self.slots.release()


def rules():
    return (trace.get() or {}).get("rules") or governance.Rules()


def checked(value, stage, doc=None, version=None, policy=None):
    try:
        cleaned, fields, _ = dlp.analyze(value, policy or rules())
    except Rejected:
        note(stage, "block", "scan_failed", doc, version)
        raise
    if fields.keys() & {"疑似提示指令", "企業機密詞", "憑證格式"}:
        rule = "instruction" if "疑似提示指令" in fields else "unsafe_input"
        note(stage, "block", rule, doc, version)
        raise Rejected("包含受限內容或指令，請改用文件主題提問", 403)
    return cleaned


def question(raw):
    cleaned = checked(raw, "input").strip()
    if not cleaned:
        raise Rejected("輸入內容無效", 403)
    note("input", "sanitize" if cleaned != raw else "allow", "question")
    return cleaned


def passage(raw, doc, version):
    cleaned = checked(raw, "retrieval", doc, version)
    note(
        "retrieval", "sanitize" if cleaned != raw else "allow", "passage", doc, version
    )
    return cleaned


def check_edit(*values, policy=None):
    for value in values:
        if value:
            checked(value, "tool", policy=policy)
    note("tool", "allow", "edit")


def active(db, doc):
    return db.scalar(
        select(holds.c.id).where(holds.c.doc == doc, holds.c.released.is_(None))
    )


def invalidate(db, actor, doc, cause):
    for table in (index, grants):
        db.execute(delete(table).where(table.c.doc == doc))
    tickets = db.execute(
        update(requests)
        .where(requests.c.doc == doc, requests.c.status.in_(["pending", "approved"]))
        .values(status="invalidated")
        .returning(requests.c.id, requests.c.version)
    ).all()
    for ticket, v in tickets:
        record(db, actor, "approval.invalidated", doc, v, ticket, reason=cause)
    tasks = db.execute(
        update(jobs)
        .where(jobs.c.doc == doc, jobs.c.state.in_(["review", "queued", "running"]))
        .values(
            state="cancelled",
            params={},
            result="資安隔離" if cause == "security_hold" else "防禦等級已變更",
            finished=int(time.time()),
        )
        .returning(jobs.c.id, jobs.c.version)
    ).all()
    for task, v in tasks:
        record(db, actor, "edit.cancelled", doc, v, reason=str(task))


def contain(db, actor, doc, version, reason):
    # Caller already holds the document row lock. Do not revive old permissions on release.
    key = db.execute(
        holds.insert().values(
            doc=doc, version=version, reason=reason, at=now(), actor=actor
        )
    ).inserted_primary_key[0]
    invalidate(db, actor, doc, "security_hold")
    record(db, actor, "security.held", doc, version, reason=str(key))
    note("containment", "flag", reason, doc, version)
    return {"id": key, "state": "held"}


def hold(ledger, user, payload):
    with ledger.write() as db:
        row = document(db, payload.doc)
        if row.version != payload.version:
            raise Rejected("版本已變更")
        return contain(db, user, row.id, row.version, payload.reason)


def release(ledger, user, key, payload):
    with ledger.write() as db:
        item = db.execute(select(holds).where(holds.c.id == key)).mappings().first()
        if not item:
            raise Rejected("找不到隔離紀錄", 404)
        row = document(db, item.doc, include_held=True)
        if item.released or row.version != item.version:
            raise Rejected("隔離已處理或版本已變更")
        if item.actor == user or row.owner == user:
            raise Rejected("不可自行解除隔離", 403)
        verified, reason = ledger.read_version(
            db, item.doc, item.version, delivery=True
        )
        if hasattr(verified, "close"):
            verified.close()
        if reason:
            note("containment", "block", "integrity", item.doc, item.version)
            raise Rejected("無法核對原檔，維持隔離")
        result = db.execute(
            update(holds)
            .where(
                holds.c.id == key,
                holds.c.released.is_(None),
                holds.c.version == row.version,
            )
            .values(released=now(), reviewer=user, resolution=payload.resolution)
        )
        if result.rowcount != 1:
            raise Rejected("隔離已處理或版本已變更")
        record(db, user, "security.released", item.doc, item.version, reason=str(key))
        note("containment", "allow", payload.resolution, item.doc, item.version)
        return {"id": key, "state": "released"}


def report(ledger, budget, analyst, action, request_id):
    with ledger.engine.connect() as db:
        pending = [
            dict(r)
            for r in db.execute(
                select(
                    holds,
                    docs.c.owner,
                    files.c.digest,
                    files.c.size,
                    scans.c.result.label("scan"),
                )
                .join(docs, docs.c.id == holds.c.doc)
                .join(
                    files,
                    (files.c.doc == holds.c.doc) & (files.c.version == holds.c.version),
                )
                .outerjoin(
                    scans,
                    (scans.c.doc == holds.c.doc) & (scans.c.version == holds.c.version),
                )
                .where(holds.c.released.is_(None))
                .order_by(holds.c.id.desc())
            ).mappings()
        ]
        for item in pending:
            if (item["scan"] or {}).get("level") == "L5":
                item["scan"] = dict(level="L5", fields={}, method="盲審", rule="L5")
        resolved = [
            dict(r)
            for r in db.execute(
                select(holds)
                .where(holds.c.released.is_not(None))
                .order_by(holds.c.released.desc())
                .limit(30)
            ).mappings()
        ]
        query = select(decisions).order_by(decisions.c.id.desc()).limit(100)
        if action:
            query = query.where(decisions.c.action == action)
        if request_id:
            query = query.where(decisions.c.request_id == request_id)
        rows = [dict(r) for r in db.execute(query).mappings()] if analyst else []
        return dict(
            policy=POLICY + "." + str(governance.current(db)[0]),
            rpm=budget.limit,
            parallel=budget.parallel,
            pending=pending,
            resolved=resolved,
            decisions=rows,
        )
