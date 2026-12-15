"""Password-directory administration. Document approval roles stay independent."""

from datetime import datetime, timezone
import hashlib
import secrets
from typing import Literal
from pydantic import BaseModel, Field, SecretStr, StrictBool, field_validator
from sqlalchemy import (
    Column,
    Integer,
    String,
    Table,
    JSON,
    select,
    update,
    text,
    delete,
)
from . import deployment
from .ledger import (
    accounts,
    bindings,
    docs,
    meta,
    Rejected,
    allowed,
    record,
    document,
    grants,
)
from .identity import revoke
from .passwords import password_record
from .intake import check, check_right, issuance


departments = Table(
    "tc_departments",
    meta,
    Column("code", String, primary_key=True),
    Column("label", String, nullable=False),
)
profiles = Table(
    "tc_member_profiles",
    meta,
    Column("name", String, primary_key=True),
    Column("label", String, nullable=False),
)
audit = Table(
    "tc_organization_log",
    meta,
    Column("id", Integer, primary_key=True),
    Column("actor", String, nullable=False),
    Column("at", String, nullable=False),
    Column("action", String, nullable=False),
    Column("target", String, nullable=False),
    Column("details", JSON, nullable=False),
)
reviews = Table(
    "tc_peer_reviews",
    meta,
    Column("doc", Integer, primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("recipient", String, primary_key=True),
    Column("state", String, nullable=False),
    Column("updated", String, nullable=False),
)


def now():
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


class Label(BaseModel, extra="forbid"):
    label: str = Field(min_length=1, max_length=64)

    @field_validator("label")
    @classmethod
    def clean(cls, value):
        if not value.strip() or not value.isprintable():
            raise ValueError()
        return value.strip()


class Department(Label):
    code: str = Field(pattern=r"^[a-zA-Z0-9_-]{1,64}$")
    previous: str | None = Field(default=None, max_length=64)


class Member(Label):
    name: str = Field(pattern=r"^[a-zA-Z0-9_-]{1,64}$")
    role: Literal["employee", "manager", "analyst", "reviewer", "admin"]
    unit: str = Field(min_length=1, max_length=64)
    password: SecretStr | None = Field(default=None, min_length=12, max_length=128)
    active: StrictBool = True
    version: str | None = Field(default=None, max_length=64)


def stamp(revision):
    return hashlib.sha256(revision.encode()).hexdigest()


def log(db, actor, action, target, **details):
    db.execute(
        audit.insert().values(
            actor=actor, at=now(), action=action, target=target, details=details
        )
    )


def lock(db):
    if db.dialect.name == "postgresql":
        db.execute(text("SELECT pg_advisory_xact_lock(884326)"))


def permitted(db, actor, revision):
    check(
        revision
        and db.scalar(
            select(accounts.c.name).where(
                accounts.c.name == actor,
                accounts.c.active,
                accounts.c.role == "admin",
                accounts.c.revision == revision,
            )
        ),
        "限帳號管理員操作",
    )


def can_setup(db):
    return not deployment.production() and not any(
        db.scalar(select(t.c[k]).limit(1)) is not None
        for t, k in [
            (accounts, "name"),
            (bindings, "account"),
            (docs, "id"),
            (audit, "id"),
            (departments, "code"),
            (issuance, "id"),
        ]
    )


def setup(ledger, request, data):
    check(request.headers.get("X-TraceCase") == "1", "需要同源操作標記")
    with ledger.write() as db:
        lock(db)
        check(can_setup(db), "此文件庫已完成初始化", 409)
        try:
            values = password_record(data.password.get_secret_value())
        except ValueError as e:
            raise Rejected(str(e), 422) from None
        db.execute(
            accounts.insert().values(
                name=data.username,
                role="admin",
                unit="operations",
                active=True,
                **values,
            )
        )
        db.execute(departments.insert().values(code="operations", label="平台管理"))
        log(db, data.username, "initialize", data.username)
    return dict(ok=True)


def units(db):
    result = {u: u for u in db.scalars(select(accounts.c.unit).distinct())}
    result.update(dict(db.execute(select(departments)).tuples().all()))
    return result


def directory(ledger, actor, revision):
    with ledger.engine.connect() as db:
        permitted(db, actor, revision)
        names = dict(db.execute(select(profiles)).tuples().all())
        return dict(
            departments=[dict(code=k, label=v) for k, v in sorted(units(db).items())],
            members=[
                dict(
                    name=r.name,
                    label=names.get(r.name, r.name),
                    unit=r.unit,
                    role=r.role,
                    active=r.active,
                    version=stamp(r.revision),
                )
                for r in db.execute(select(accounts).order_by(accounts.c.name))
            ],
            history=[
                dict(r)
                for r in db.execute(
                    select(audit).order_by(audit.c.id.desc()).limit(60)
                ).mappings()
            ],
        )


def department(ledger, actor, revision, item):
    with ledger.write() as db:
        lock(db)
        permitted(db, actor, revision)
        label = units(db).get(item.code)
        check(item.previous == label, "部門代碼重複或資料已更新", 409)
        if label is not None:
            db.execute(delete(departments).where(departments.c.code == item.code))
        db.execute(departments.insert().values(code=item.code, label=item.label))
        log(
            db,
            actor,
            "department.rename" if label else "department.add",
            item.code,
            previous=label,
            label=item.label,
        )
    return dict(ok=True)


def member(ledger, actor, revision, item, existing=None):
    check(item.name != actor, "不可編輯自己的管理權限")
    check(existing is None or existing == item.name, "帳號不符", 422)
    with ledger.write() as db:
        lock(db)
        permitted(db, actor, revision)
        row = db.execute(
            select(accounts).where(accounts.c.name == item.name).with_for_update()
        ).first()
        check(item.unit in units(db), "請先建立部門", 422)
        if existing is None:
            check(not row and item.version is None, "帳號已存在", 409)
            check(item.active and item.password, "請設定初始密碼", 422)
        else:
            check(
                row and item.version == stamp(row.revision),
                "帳號已變更，請更新後重試",
                409,
            )
        values = dict(
            role=item.role,
            unit=item.unit,
            active=item.active,
            revision=secrets.token_hex(16),
        )
        if item.password is not None:
            try:
                values.update(password_record(item.password.get_secret_value()))
            except ValueError as e:
                raise Rejected(str(e), 422) from None
        if row:
            if (row.role, row.unit, row.active) != (item.role, item.unit, item.active):
                revoke(db, item.name)
            db.execute(
                update(accounts).where(accounts.c.name == item.name).values(**values)
            )
            db.execute(delete(profiles).where(profiles.c.name == item.name))
        else:
            db.execute(accounts.insert().values(name=item.name, **values))
        db.execute(profiles.insert().values(name=item.name, label=item.label))
        log(
            db,
            actor,
            "member.update" if row else "member.add",
            item.name,
            unit=item.unit,
            role=item.role,
            active=item.active,
            password_changed=bool(item.password),
            previous=dict(role=row.role, unit=row.unit, active=row.active)
            if row
            else None,
        )
    return dict(ok=True)


def people(ledger, roles, actor):
    with ledger.engine.connect() as db:
        names = dict(db.execute(select(profiles)).tuples().all())
    return [
        dict(name=k, label=names.get(k, k), role=v)
        for k, v in sorted(
            roles.copy().items(), key=lambda kv: (kv[1] != "manager", kv[0])
        )
        if k != actor
        and (ledger.units is None or ledger.units.get(k) == ledger.units.get(actor))
    ]


def assignment(db, doc, version, recipient, review):
    db.execute(
        delete(reviews).where(
            reviews.c.doc == doc,
            reviews.c.version == version,
            reviews.c.recipient == recipient,
        )
    )
    if review:
        db.execute(
            reviews.insert().values(
                doc=doc,
                version=version,
                recipient=recipient,
                state="open",
                updated=now(),
            )
        )


def attach_reviews(db, documents, user):
    items = {d["id"]: d for d in documents}
    for item in documents:
        item["reviews"] = []
    q = (
        select(reviews)
        .join(
            grants,
            (reviews.c.doc == grants.c.doc)
            & (reviews.c.version == grants.c.version)
            & (reviews.c.recipient == grants.c.recipient),
        )
        .where(reviews.c.doc.in_(list(items)))
    )
    for r in db.execute(q):
        item = items[r.doc]
        if r.version == item["version"] and user in (item["owner"], r.recipient):
            item["reviews"].append(
                dict(recipient=r.recipient, state=r.state, updated=r.updated)
            )


def feedback(ledger, user, doc, version, approve):
    with ledger.write() as db:
        row = document(db, doc)
        check(
            row.owner != user
            and row.version == version
            and allowed(db, row, user, ledger.units),
            "無權回覆這份文件",
        )
        check_right(db, doc, version, "preview")
        state = "approved" if approve else "returned"
        result = db.execute(
            update(reviews)
            .where(
                reviews.c.doc == doc,
                reviews.c.version == version,
                reviews.c.recipient == user,
                reviews.c.state == "open",
            )
            .values(state=state, updated=now())
        )
        check(result.rowcount == 1, "沒有待回覆的交辦", 409)
        record(db, user, "peer." + state, doc, version)
    return dict(state=state)
