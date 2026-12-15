"""Versioned edit policies, delegated approvals."""

import time
from typing import Literal

from pydantic import BaseModel, Field, ConfigDict, model_validator
from sqlalchemy import JSON, Column, Integer, String, Table, select, update

from .ledger import Rejected, document, jobs, meta, record, scans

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


class Step(BaseModel):
    model_config = ConfigDict(extra="forbid")
    op: Literal["replace", "append", "trim", "uppercase", "lowercase"]
    find: str = Field(default="", max_length=100)
    value: str = Field(default="", max_length=200)

    @model_validator(mode="after")
    def arguments(self):
        if self.op == "replace":
            if not self.find or self.find == self.value:
                raise ValueError("請指定相異的替換文字")
        elif self.find or (
            not self.value.strip() if self.op == "append" else self.value
        ):
            raise ValueError("模組參數不符")
        return self


class Policy(BaseModel):
    model_config = ConfigDict(extra="forbid")
    name: str = Field(min_length=1, max_length=60, pattern=r"^\S")
    level: Literal["L1", "L2", "L3", "L4", "L5"]
    match: Literal["review", "deny", "run"]
    otherwise: Literal["review", "deny", "run"]
    find: str | None = Field(default=None, min_length=1, max_length=100)
    replacement: str | None = Field(default=None, max_length=200)
    steps: list[Step] | None = Field(default=None, min_length=1, max_length=8)

    @model_validator(mode="after")
    def validate_pipeline(self):
        if self.steps is None:
            if not self.find or self.replacement is None:
                raise ValueError("缺少模組")
        elif self.find is not None or self.replacement is not None:
            raise ValueError("不可混用兩種流程格式")
        return self

    def inspect(self, policy=None):
        from .security import check_edit

        check_edit(self.name, self.find, self.replacement, policy=policy)
        for step in self.steps or []:
            check_edit(step.find, step.value, policy=policy)


class Run(BaseModel):
    repeat: Literal["once", "daily", "weekly"] = "once"
    runs: int = Field(default=1, ge=1, le=52)
    model_config = ConfigDict(extra="forbid")
    due: int | None = Field(default=None, ge=0)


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
                if job.params.get("workflow"):
                    continue
                if units.get(job.actor) == unit and job.actor in roles:
                    reviews.append(
                        dict(
                            id=job.id,
                            doc=job.doc,
                            version=job.version,
                            actor=job.actor,
                            steps=job.params.get("steps"),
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
            or job.params.get("workflow")
            or job.actor == user
            or job.actor not in roles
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
