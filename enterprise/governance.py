"""Versioned, two-person control of the organization-wide document policy."""

from datetime import datetime, timezone
from typing import Literal
from pydantic import BaseModel, Field, field_validator
from sqlalchemy import (
    delete,
    JSON,
    Column,
    Integer,
    String,
    Table,
    select,
    update,
    text,
)
from .ledger import meta, Rejected, index, requests, record
from engine.screen import normalize

changes = Table(
    "tc_security_policy",
    meta,
    Column("id", Integer, primary_key=True),
    Column("base", Integer, nullable=False),
    Column("author", String, nullable=False),
    Column("created", String, nullable=False),
    Column("spec", JSON, nullable=False),
    Column("state", String, nullable=False),
    Column("reviewer", String),
    Column("decided", String),
)


class Rules(BaseModel, extra="forbid"):
    terms: list[str] = Field(default_factory=list, max_length=30)
    threshold: float = Field(default=0.90, ge=0.50, le=0.99)
    hold: Literal["L3", "L4", "L5"] = "L5"
    burst: int = Field(default=3, ge=2, le=50)
    public_prefix: str = Field(default="", max_length=25, pattern=r"^[^\r\n]*$")
    restricted_units: list[str] = Field(default_factory=list, max_length=20)

    @field_validator("terms", "restricted_units")
    @classmethod
    def clean(cls, items, info):
        values = [normalize(i).strip() for i in items]
        if info.field_name == "terms":
            values = [v.lower() for v in values]
        if any(
            not (1 if info.field_name == "restricted_units" else 2) <= len(v) <= 40
            or not v.isprintable()
            for v in values
        ):
            raise ValueError()
        return sorted(set(values))


class Proposal(BaseModel, extra="forbid"):
    base: int = Field(ge=0)
    spec: Rules


class Trial(BaseModel, extra="forbid"):
    sample: str = Field(min_length=1, max_length=500)
    spec: Rules


def now():
    return datetime.now(timezone.utc).isoformat()


def current(db, lock=False):
    if lock and db.dialect.name == "postgresql":
        db.execute(text("SELECT pg_advisory_xact_lock(884321)"))
    row = (
        db.execute(
            select(changes)
            .where(changes.c.state == "approved")
            .order_by(changes.c.id.desc())
            .limit(1)
        )
        .mappings()
        .first()
    )
    return (row.id, Rules(**row.spec)) if row else (0, Rules())


def overview(ledger):
    from . import deployment
    from engine import dlp, fileguard

    with ledger.engine.connect() as db:
        rev, spec = current(db)
        reviews = exception_queue(db)
        rows = (
            db.execute(select(changes).order_by(changes.c.id.desc()).limit(50))
            .mappings()
            .all()
        )
    try:
        caps = dlp.capabilities()
    except Rejected:
        caps = {"offline": True}
    try:
        av_ready = fileguard.antivirus(b"health") == "clean"
    except OSError:
        av_ready = False
    return dict(
        revision=rev,
        spec=spec.model_dump(),
        history=[dict(r) for r in rows],
        exceptions=reviews,
        services=dict(
            production=deployment.production(),
            clamd=av_ready,
            **caps,
        ),
    )


def propose(ledger, user, item):
    with ledger.write() as db:
        if current(db, True)[0] != item.base:
            raise Rejected("策略已更新，請重新載入")
        if db.scalar(select(changes.c.id).where(changes.c.state == "pending")):
            raise Rejected("已有待覆核的提案")
        key = db.execute(
            changes.insert().values(
                base=item.base,
                author=user,
                created=now(),
                state="pending",
                spec=item.spec.model_dump(),
            )
        ).inserted_primary_key[0]
        return dict(id=key, state="pending")


def decide(ledger, user, key, approve):
    with ledger.write() as db:
        rev, _ = current(db, True)
        item = db.execute(select(changes).where(changes.c.id == key)).mappings().first()
        if not item or item.base != rev or item.state != "pending":
            raise Rejected("此提案已處理或過期")
        if item.author == user:
            raise Rejected("不得自行核准", 403)
        state = "approved" if approve else "rejected"
        db.execute(
            update(changes)
            .where(changes.c.id == key)
            .values(state=state, reviewer=user, decided=now())
        )
        if approve:
            db.execute(delete(index))
            revoked = db.execute(
                update(requests)
                .where(requests.c.status.in_(["pending", "approved"]))
                .values(status="invalidated")
                .returning(requests.c.id, requests.c.doc, requests.c.version)
            ).all()
            for ticket, doc, v in revoked:
                record(
                    db, user, "approval.invalidated", doc, v, ticket, reason="policy"
                )
        return dict(id=key, state=state)


exceptions = Table(
    "tc_unit_reviews",
    meta,
    Column("ticket", Integer, primary_key=True),
    Column("unit", String, nullable=False),
    Column("revision", Integer, nullable=False),
    Column("state", String, nullable=False),
    Column("reviewer", String),
    Column("decided", String),
)


def exception_queue(db):
    import time

    q = (
        select(
            exceptions,
            requests.c.doc,
            requests.c.version,
            requests.c.owner,
            requests.c.approver,
            requests.c.expires,
        )
        .join(requests, requests.c.id == exceptions.c.ticket)
        .where(requests.c.status == "approved", requests.c.expires > int(time.time()))
        .order_by(exceptions.c.ticket.desc())
        .limit(100)
    )
    return [dict(r) for r in db.execute(q).mappings()]


def vote(ledger, user, key, approve):
    from .ledger import ticket
    from .security import active
    import time

    with ledger.write() as db:
        doc, request = ticket(db, key)
        item = (
            db.execute(
                select(exceptions).where(exceptions.c.ticket == key).with_for_update()
            )
            .mappings()
            .first()
        )
        if (
            not item
            or item.state != "pending"
            or request.status != "approved"
            or request.expires <= time.time()
            or doc.version != request.version
            or active(db, doc.id)
            or current(db)[0] != item.revision
            or not ledger.units
            or ledger.units.get(request.owner) != item.unit
        ):
            raise Rejected("未找到有效的單位例外申請")
        if user in (request.owner, doc.owner, request.approver):
            raise Rejected("需要獨立覆核", 403)
        state = "approved" if approve else "rejected"
        db.execute(
            update(exceptions)
            .where(exceptions.c.ticket == key)
            .values(state=state, reviewer=user, decided=now())
        )
        record(db, user, "exception." + state, doc.id, doc.version, key)
        return dict(id=key, state=state)
