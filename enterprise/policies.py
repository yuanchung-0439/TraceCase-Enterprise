"""Versioned edit policies, delegated approvals and observable behavior baselines."""

import time
from datetime import datetime, timedelta, timezone
from typing import Literal

from pydantic import BaseModel, Field
from sqlalchemy import JSON, Column, Integer, String, Table, select, update

from .ledger import Rejected, document, events, jobs, meta, record, scans

policies = Table(
    "tc_policies",
    meta,
    Column("id", Integer, primary_key=True),
    Column("owner", String, nullable=False),
    Column("spec", JSON, nullable=False),
)
delegates = Table(
    "tc_delegations",
    meta,
    Column("id", Integer, primary_key=True),
    Column("manager", String, nullable=False),
    Column("agent", String, nullable=False),
    Column("expires", Integer, nullable=False),
    Column("unit", String, nullable=False),
)


class Policy(BaseModel):
    name: str = Field(min_length=1, max_length=60)
    level: Literal["L2", "L3", "L4"]
    match: Literal["review", "deny", "run"]
    otherwise: Literal["review", "deny", "run"]
    find: str = Field(min_length=1, max_length=100)
    replacement: str = Field(max_length=200)


class Delegate(BaseModel):
    agent: str
    hours: int = Field(ge=0, le=168)


def policy_route(db, user, key, doc, version):
    spec = db.scalar(
        select(policies.c.spec).where(policies.c.owner == user, policies.c.id == key)
    )
    if not spec:
        raise Rejected("工作流程不存在", 404)
    scan = db.scalar(
        select(scans.c.result).where(scans.c.doc == doc, scans.c.version == version)
    )
    route = (
        spec["match"]
        if (scan or {}).get("level", "L4") >= spec["level"]
        else spec["otherwise"]
    )
    if route == "deny":
        raise Rejected("流程條件禁止本次編輯", 403)
    return spec, route


def delegate(ledger, user, roles, payload):
    units = ledger.units or {k: "default" for k in roles}
    if (
        roles.get(payload.agent) != "employee"
        or units.get(payload.agent) != units[user]
    ):
        raise Rejected("僅能委派同單位員工", 403)
    now = int(time.time())
    with ledger.write() as db:
        db.execute(
            update(delegates)
            .where(
                delegates.c.manager == user,
                delegates.c.agent == payload.agent,
                delegates.c.expires > now,
            )
            .values(expires=now)
        )
        if payload.hours:
            db.execute(
                delegates.insert().values(
                    manager=user,
                    agent=payload.agent,
                    unit=units[user],
                    expires=now + 3600 * payload.hours,
                )
            )
    return {"agent": payload.agent, "expires": now + 3600 * payload.hours}


def approver(db, ledger, user, roles):
    units = ledger.units or {k: "default" for k in roles}
    if roles.get(user) == "manager":
        return units[user]
    if roles.get(user) == "employee":
        for row in db.execute(
            select(delegates)
            .where(delegates.c.agent == user, delegates.c.expires > time.time())
            .with_for_update()
        ).mappings():
            if (
                roles.get(row.manager) == "manager"
                and units.get(user) == units.get(row.manager) == row.unit
            ):
                return row.unit
    return None


def inbox(ledger, user, roles):
    units = ledger.units or {k: "default" for k in roles}
    with ledger.engine.begin() as db:
        unit = approver(db, ledger, user, roles)
        reviews = []
        if unit:
            for job in db.execute(
                select(jobs).where(jobs.c.state == "review", jobs.c.actor != user)
            ).mappings():
                if units.get(job.actor) == unit and roles.get(job.actor) == "employee":
                    reviews.append(
                        dict(
                            id=job.id,
                            doc=job.doc,
                            version=job.version,
                            actor=job.actor,
                            find=job.params["find"],
                            replacement=job.params["replacement"],
                        )
                    )
        grants = [
            dict(row)
            for row in db.execute(
                select(delegates).where(
                    delegates.c.manager == user, delegates.c.expires > time.time()
                )
            ).mappings()
        ]
        return dict(reviews=reviews, delegations=grants)


def decide(ledger, user, roles, key, approve):
    with ledger.write() as db:
        unit = approver(db, ledger, user, roles)
        job = db.execute(select(jobs).where(jobs.c.id == key)).mappings().first()
        if (
            not unit
            or not job
            or job.actor == user
            or roles.get(job.actor) != "employee"
            or (ledger.units and ledger.units.get(job.actor) != unit)
        ):
            raise Rejected("無權覆核", 403)
        doc = document(db, job.doc, editing=approve)
        if approve and doc.version != job.version:
            raise Rejected("版本已變更")
        state = "queued" if approve else "cancelled"
        result = db.execute(
            update(jobs)
            .where(jobs.c.id == key, jobs.c.state == "review")
            .values(
                state=state,
                params=job.params if approve else {},
                result=None if approve else "主管退回",
            )
        )
        if not result.rowcount:
            raise Rejected("已處理")
        record(
            db,
            user,
            "edit.approved" if approve else "edit.rejected",
            job.doc,
            job.version,
            reason=str(key),
        )
        return {"state": state}


def behavior(ledger):
    now = datetime.now(timezone.utc)
    stats = {}
    with ledger.engine.connect() as db:
        rows = db.execute(
            select(events)
            .where(
                events.c.at >= (now - timedelta(days=8)).isoformat(),
                events.c.kind.in_(["transfer.completed", "access.denied"]),
            )
            .order_by(events.c.id)
        ).mappings()
        for e in rows:
            age = (now - datetime.fromisoformat(e.at)).total_seconds()
            row = stats.setdefault(
                e.actor,
                dict(actor=e.actor, downloads=0, denied=0, prior=0, evidence=[]),
            )
            if age >= 86400:
                if e.kind == "transfer.completed":
                    row["prior"] += 1
                continue
            row["downloads" if e.kind == "transfer.completed" else "denied"] += 1
            row["evidence"].append(e.id)
    for item in stats.values():
        baseline = item.pop("prior") / 7
        item["baseline"] = round(baseline, 2)
        item["evidence"] = item["evidence"][-10:]
        item["score"] = min(
            100,
            15 * item["denied"]
            + round(10 * max(0, item["downloads"] - max(2, baseline * 2))),
        )
    return sorted(stats.values(), key=lambda i: -i["score"])
