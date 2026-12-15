"""Single-organization document operations. State changes and their evidence share a transaction."""

import hashlib
import logging
import time
from contextlib import contextmanager, nullcontext
from datetime import datetime, timedelta, timezone

from botocore.exceptions import BotoCoreError, ClientError
from sqlalchemy import (
    JSON,
    BigInteger,
    Boolean,
    Column,
    ForeignKey,
    Integer,
    LargeBinary,
    MetaData,
    String,
    Table,
    UniqueConstraint,
    create_engine,
    delete,
    select,
    text,
    update,
)

from .inspection import inspect
from .screen import SECRETS, normalize, instruction

meta = MetaData()
environment = Table("tc_environment", meta, Column("name", String, primary_key=True))
accounts = Table(
    "tc_password_accounts",
    meta,
    Column("name", String, primary_key=True),
    Column("role", String, nullable=False),
    Column("unit", String, nullable=False),
    Column("active", Boolean, nullable=False),
    Column("salt", LargeBinary, nullable=False),
    Column("digest", LargeBinary, nullable=False),
    Column("revision", String, nullable=False),
)
bindings = Table(
    "tc_directory",
    meta,
    Column("account", String, primary_key=True),
    Column("subject", String, unique=True, nullable=False),
    Column("role", String),
    Column("unit", String),
)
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
    Column("size", BigInteger, nullable=False),
    Column("body", LargeBinary, nullable=False),
)
scans = Table(
    "tc_inspections",
    meta,
    Column("doc", Integer, primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("result", JSON, nullable=False),
    Column("object_key", String),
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
    Column("bytes", BigInteger),
    Column("reason", String),
)
grants = Table(
    "tc_grants",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("recipient", String, primary_key=True),
)
previews = Table(
    "tc_previews",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("lines", JSON, nullable=False),
)
alerts = Table(
    "tc_alerts",
    meta,
    Column("id", ForeignKey(events.c.id), primary_key=True, autoincrement=False),
    Column("rule", String, nullable=False),
    Column("linked", JSON, nullable=False),
)
cases = Table(
    "tc_reviews",
    meta,
    Column("id", ForeignKey(alerts.c.id), primary_key=True, autoincrement=False),
    Column("envelope", JSON, nullable=False),
)
filing = Table(
    "tc_filing",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("folder", String, nullable=False),
    Column("locked", Boolean, nullable=False),
    Column("trashed", Boolean, nullable=False),
)
tags = Table(
    "tc_tags",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("labels", String, nullable=False),
)
index = Table(
    "tc_passages",
    meta,
    Column("doc", ForeignKey(docs.c.id), primary_key=True),
    Column("version", Integer, primary_key=True),
    Column("part", Integer, primary_key=True),
    Column("model", String, nullable=False),
    Column("terms", JSON, nullable=False),
    Column("vector", LargeBinary, nullable=False),
)


jobs = Table(
    "tc_edits",
    meta,
    Column("id", Integer, primary_key=True),
    Column("actor", String, nullable=False),
    Column("doc", ForeignKey(docs.c.id), nullable=False),
    Column("version", Integer, nullable=False),
    Column("due", Integer, nullable=False),
    Column("state", String, nullable=False, index=True),
    Column("params", JSON, nullable=False),
    Column("result", String),
    Column("started", Integer),
    Column("finished", Integer),
)
TTL = 900


class Rejected(Exception):
    def __init__(self, message, status=409):
        super().__init__(message)
        self.status = status


def record(db, user, kind, doc, version, ticket=None, size=None, reason=None):
    if kind == "transfer.completed" and db.dialect.name == "postgresql":
        db.execute(
            text("SELECT pg_advisory_xact_lock(hashtext(:actor))"), {"actor": user}
        )
    now = datetime.now(timezone.utc)
    event = db.execute(
        events.insert().values(
            at=now.isoformat(),
            actor=user,
            kind=kind,
            doc=doc,
            version=version,
            ticket=ticket,
            bytes=size,
            reason=reason,
        )
    ).inserted_primary_key[0]
    rule = {
        "access.denied": "拒絕存取",
        "transfer.unknown": "傳輸缺少結尾",
        "transfer.interrupted": "傳輸中斷",
        "approval.invalidated": "版本失效",
    }.get(kind)
    linked = []
    if kind == "transfer.completed":
        scan = db.scalar(
            select(scans.c.result).where(scans.c.doc == doc, scans.c.version == version)
        )
        from .governance import current

        burst = current(db)[1].burst
        if scan and scan["level"] in ("L3", "L4", "L5"):
            rule = "敏感文件交付"
        recent = db.scalars(
            select(events.c.id)
            .where(
                events.c.actor == user,
                events.c.kind == kind,
                events.c.at >= (now - timedelta(minutes=10)).isoformat(),
            )
            .order_by(events.c.id.desc())
            .limit(burst)
        ).all()
        if len(recent) == burst:
            rule = "十分鐘內交付三次" if burst == 3 else f"十分鐘內交付{burst}次"
            linked = sorted(recent)
    if rule:
        db.execute(alerts.insert().values(id=event, rule=rule, linked=linked))


def allowed(db, row, user, units):
    if row.owner == user:
        return True
    if units is not None and (
        row.owner not in units or units[row.owner] != units.get(user)
    ):
        return False
    from .intake import check_right

    try:
        check_right(db, row.id, row.version, "share")
    except Rejected:
        return False
    return bool(
        db.scalar(
            select(grants.c.doc).where(
                grants.c.doc == row.id,
                grants.c.version == row.version,
                grants.c.recipient == user,
            )
        )
    )


def document(db, doc, *, include_trash=False, editing=False, include_held=False):
    from .security import active, note

    row = (
        db.execute(select(docs).where(docs.c.id == doc).with_for_update())
        .mappings()
        .first()
    )
    if not row:
        raise Rejected("找不到文件", 404)
    if not include_held and active(db, doc):
        note("access", "block", "held", doc, row.version)
        raise Rejected("此文件正由資安人員隔離", 403)
    status = db.execute(select(filing).where(filing.c.doc == doc)).mappings().first()
    if status and status.trashed and not include_trash:
        raise Rejected("文件已移入回收桶", 409)
    if status and status.locked and editing:
        raise Rejected("文件已鎖定")
    return row


def ticket(db, key):
    req = db.execute(select(requests).where(requests.c.id == key)).mappings().first()
    if not req:
        raise Rejected("找不到申請", 404)
    # Always lock document before request, including during publication of a new version.
    doc = document(db, req.doc, include_trash=True, include_held=True)
    req = (
        db.execute(select(requests).where(requests.c.id == key).with_for_update())
        .mappings()
        .one()
    )
    return doc, req


class Ledger:
    def __init__(self, url, bucket=None, units=None):
        self.units = units
        self.bucket = bucket
        self.engine = create_engine(
            url, connect_args={"timeout": 15} if url.startswith("sqlite") else {}
        )
        from .security import holds

        from . import intake, organization

        assert (
            holds.metadata
            is intake.issuance.metadata
            is organization.departments.metadata
            is meta
        )
        meta.create_all(self.engine)
        from .deployment import production

        with self.write() as db:
            registered = db.scalar(select(environment.c.name))
            if production() and not registered:
                if db.scalar(select(docs.c.id).limit(1)):
                    raise ValueError("正式模式首次啟動需使用空白文件庫")
                db.execute(environment.insert().values(name="production"))
            elif registered and not production():
                raise ValueError("正式文件庫禁止本機模式存取")
            if db.dialect.name == "postgresql":
                # Existing desktop volumes used 32-bit byte counters.
                for table, column in (("tc_versions", "size"), ("tc_events", "bytes")):
                    legacy = db.scalar(
                        text(
                            "select 1 from information_schema.columns where table_schema=current_schema() and table_name=:t and column_name=:c and data_type='integer'"
                        ),
                        dict(t=table, c=column),
                    )
                    if legacy:
                        if production():
                            raise ValueError(
                                "請先依企業部署手冊升級位元組欄位至 bigint"
                            )
                        db.exec_driver_sql(
                            f"ALTER TABLE {table} ALTER COLUMN {column} TYPE bigint"
                        )

    @contextmanager
    def write(self):
        with self.engine.begin() as db:
            if db.dialect.name == "sqlite":
                db.exec_driver_sql("BEGIN IMMEDIATE")
            yield db

    def assess(self, name, body, revision, policy, *, allow_manual=False):
        from .security import note
        from . import dlp, fileguard

        try:
            av = fileguard.antivirus(body)
        except OSError:
            note("ingest", "block", "av_offline")
            raise Rejected("防毒服務無法使用", 503) from None
        if av == "infected":
            note("ingest", "block", "malware")
            raise Rejected("檔案未通過防毒檢查", 422)
        try:
            result = inspect(name, body, policy=policy, allow_manual=allow_manual)
        except Rejected:
            note("ingest", "block", "scan_failed")
            raise
        result.update(antivirus=av, revision=revision)
        if (
            result["level"] == "未判定"
            or SECRETS.intersection(result["fields"])
            or dlp.sensitive(normalize(name))
            or instruction(normalize(name))
            or (
                policy.terms
                and next(
                    dlp.keywords(tuple(policy.terms)).iter(normalize(name).lower()),
                    None,
                )
            )
        ):
            note(
                "ingest",
                "block",
                "scan_failed" if result["level"] == "未判定" else "secret",
            )
            raise Rejected("無法完成檢測或含憑證格式，禁止發布", 422)
        return result

    def rescan(self, user, doc, version):
        from . import governance, security

        with self.write() as db:
            row = document(db, doc)
            if row.version != version:
                raise Rejected("只可複檢目前版本")
            revision, policy = governance.current(db)
            prior = (
                db.execute(
                    select(scans).where(scans.c.doc == doc, scans.c.version == version)
                )
                .mappings()
                .one()
            )
            body, error = self.read_version(db, doc, version, internal=True)
            if error:
                raise Rejected("無法核對檔案")
        result = self.assess(row.name, body, revision, policy)
        with self.write() as db:
            if (
                document(db, doc).version != version
                or governance.current(db, True)[0] != revision
            ):
                raise Rejected("策略或文件已變更")
            if (
                db.scalar(
                    select(scans.c.result).where(
                        scans.c.doc == doc, scans.c.version == version
                    )
                )
                != prior.result
            ):
                raise Rejected("檢測或防禦等級已變更", 409)
            result["detected"] = result["level"]
            result["level"] = max(result["level"], prior.result["level"])
            pointer = prior.object_key
            if self.bucket and (
                prior.result["level"] != result["level"]
                or not pointer
                or pointer.startswith("versions/")
            ):
                pointer = self.bucket.put(body, result["level"])
                if self.bucket.read(pointer, len(body)) != body:
                    raise Rejected("重新分區驗證失敗", 503)
                db.execute(
                    update(files)
                    .where(files.c.doc == doc, files.c.version == version)
                    .values(body=b"")
                )
            lines = result.pop("preview")
            if result["level"] == "L5":
                lines = []
            db.execute(
                update(previews)
                .where(previews.c.doc == doc, previews.c.version == version)
                .values(lines=lines)
            )
            db.execute(
                update(scans)
                .where(scans.c.doc == doc, scans.c.version == version)
                .values(result=result, object_key=pointer)
            )
            db.execute(delete(index).where(index.c.doc == doc))
            record(db, user, "security.rescanned", doc, version, reason=str(revision))
            held = result["level"] >= policy.hold
            if held:
                security.contain(db, user, doc, version, "classification")
            security.note(
                "ingest", "flag" if held else "allow", "scanned", doc, version
            )
        if prior.object_key and prior.object_key != pointer:
            try:
                self.bucket.remove(prior.object_key)
            except (BotoCoreError, ClientError, OSError):
                logging.error(
                    "Previous storage cleanup failed for document %s version %s",
                    doc,
                    version,
                )
        return dict(level=result["level"], held=held, revision=revision)

    def publish(
        self,
        user,
        name,
        body,
        doc=None,
        base=None,
        job=None,
        claim=None,
        expected_revision=None,
        admission=None,
        transaction=None,
    ):
        from .security import contain, note

        from . import governance, vault, intake

        streamed = hasattr(body, "read")
        size = admission["size"] if streamed else len(body)
        digest = admission["digest"] if streamed else hashlib.sha256(body).hexdigest()
        if admission and (admission["digest"] != digest or admission["size"] != size):
            raise Rejected("收件檔案已異動")
        with (
            nullcontext(transaction)
            if transaction is not None
            else self.engine.connect()
        ) as reader:
            revision, policy = governance.current(reader)
        if expected_revision is not None and revision != expected_revision:
            raise Rejected("流程政策版本已過期")
        result = (
            dict(admission["scan"])
            if admission
            else self.assess(name, body, revision, policy)
        )
        suspect = not admission and result["level"] >= policy.hold
        reason = (
            "instruction" if "疑似提示指令" in result["fields"] else "classification"
        )
        if job and suspect:
            raise Rejected("編輯結果須隔離，原版保留", 422)
        with (
            nullcontext(transaction) if transaction is not None else self.write()
        ) as db:
            if governance.current(db, True)[0] != revision:
                raise Rejected("檢測期間策略已更新，請重新提交")
            if doc is None:
                version = 1
                doc = db.execute(
                    docs.insert().values(owner=user, name=name, version=1)
                ).inserted_primary_key[0]
            else:
                row = document(db, doc, editing=True)
                if row.owner != user:
                    raise Rejected("非文件擁有者", 403)
                if base != row.version or row.name != name:
                    raise Rejected("版本已更新或檔名不符，請重新整理")
                previous = db.scalar(
                    select(scans.c.result).where(
                        scans.c.doc == doc, scans.c.version == base
                    )
                )
                if previous:
                    if admission and previous["level"] > result["level"]:
                        raise Rejected("基底版本分級已變更，請重新送審", 409)
                    result["level"] = max(result["level"], previous["level"])
                if job is not None:
                    intake.check_right(db, doc, base, "preview")
                    route, _ = intake.routing(
                        db, user, name, size, result["level"], False
                    )
                    if route:
                        raise Rejected("輸出須重新上傳送審", 403)
                    current = (
                        db.execute(
                            select(jobs).where(jobs.c.id == job).with_for_update()
                        )
                        .mappings()
                        .one()
                    )
                    if (
                        not claim
                        or current.state != "running"
                        or current.params.get("claim") != claim
                    ):
                        raise Rejected("工作租約失效")
                db.execute(delete(index).where(index.c.doc == doc))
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
                previews.insert().values(
                    doc=doc, version=version, lines=result.pop("preview")
                )
            )
            try:
                if streamed:
                    pointer = vault.write(
                        db, self.bucket, body, result["level"], digest
                    )
                else:
                    pointer = (
                        self.bucket.put(body, result["level"]) if self.bucket else None
                    )
            except (BotoCoreError, ClientError) as exc:
                raise Rejected("文件儲存失敗", 503) from exc
            db.execute(
                scans.insert().values(
                    doc=doc, version=version, result=result, object_key=pointer
                )
            )
            db.execute(
                files.insert().values(
                    doc=doc,
                    version=version,
                    digest=digest,
                    body=b"" if pointer else body,
                    size=size,
                )
            )
            record(db, user, "version.published", doc, version, size=size)
            if job is not None:
                from .jobs import enqueue_next

                done = db.execute(
                    update(jobs)
                    .where(
                        jobs.c.id == job,
                        jobs.c.state == "running",
                        jobs.c.doc == doc,
                        jobs.c.version == base,
                        jobs.c.actor == user,
                    )
                    .values(
                        state="completed",
                        result=f"v{version}",
                        finished=int(time.time()),
                        params={},
                    )
                )
                if not done.rowcount:
                    raise Rejected("排程已變更")
                record(db, user, "edit.completed", doc, version, reason=str(job))
                enqueue_next(db, current, version)
            note(
                "ingest",
                "flag" if suspect else "allow",
                reason if suspect else "scanned",
                doc,
                version,
            )
            if suspect:
                contain(db, "system", doc, version, reason)
            if (
                not suspect
                and job is None
                and result["level"] != "L5"
                and not result.get("opaque")
            ):
                from .workflows import trigger

                trigger(db, user, doc, version, "upload" if version == 1 else "update")
            return dict(doc=doc, version=version, digest=digest, held=suspect)

    def grant(self, user, doc, version, recipient, enable, review=False):
        from . import organization

        with self.write() as db:
            row = document(db, doc)
            if (
                row.owner != user
                or recipient == user
                or (
                    self.units is not None and self.units[user] != self.units[recipient]
                )
            ):
                raise Rejected("僅能授權同單位其他員工", 403)
            if row.version != version:
                raise Rejected("版本已更新")
            if enable:
                from .intake import check_right

                check_right(db, doc, version, "share")
                if review:
                    check_right(db, doc, version, "preview")
            granted = db.scalar(
                select(grants.c.doc).where(
                    grants.c.doc == doc,
                    grants.c.version == version,
                    grants.c.recipient == recipient,
                )
            )
            if bool(granted) == enable:
                raise Rejected("授權狀態已更新")
            organization.assignment(db, doc, version, recipient, review and enable)
            if review and enable:
                record(db, user, "peer.assigned", doc, version, reason=recipient)
            if enable:
                db.execute(
                    grants.insert().values(
                        doc=doc, version=version, recipient=recipient
                    )
                )
            else:
                db.execute(
                    delete(grants).where(
                        grants.c.doc == doc,
                        grants.c.version == version,
                        grants.c.recipient == recipient,
                    )
                )
                pending = db.scalars(
                    select(requests.c.id).where(
                        requests.c.doc == doc,
                        requests.c.version == version,
                        requests.c.owner == recipient,
                        requests.c.status.in_(["pending", "approved"]),
                    )
                ).all()
                for key in pending:
                    db.execute(
                        update(requests)
                        .where(requests.c.id == key)
                        .values(status="invalidated")
                    )
                    record(
                        db,
                        user,
                        "approval.invalidated",
                        doc,
                        version,
                        key,
                        reason="grant_revoked",
                    )
            record(
                db,
                user,
                "grant.added" if enable else "grant.revoked",
                doc,
                version,
                reason=recipient,
            )
            if enable:
                from .workflows import trigger

                trigger(db, user, doc, version, "grant")
            return {"granted": enable}

    def preview(self, user, doc, version):
        with self.write() as db:
            row = document(db, doc)
            if not allowed(db, row, user, self.units):
                raise Rejected("無權預覽", 403)
            if row.version != version:
                raise Rejected("版本已更新")
            from .intake import check_right

            check_right(db, doc, version, "preview")
            lines = db.scalar(
                select(previews.c.lines).where(
                    previews.c.doc == doc, previews.c.version == version
                )
            )
            if not lines:
                raise Rejected("此版本無法預覽")
            record(db, user, "preview.masked", doc, version)
            return dict(
                lines=lines,
                watermark=f"{user} · DOC-{doc} v{version} · {datetime.now(timezone.utc).isoformat()}",
            )

    def request(self, user, doc, version, purpose, nonce):
        with self.write() as db:
            row = document(db, doc)
            if not allowed(db, row, user, self.units):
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
            if self.units is not None and (
                r.owner not in self.units
                or self.units[r.owner] != self.units[user]
                or self.units.get(doc.owner) != self.units[user]
            ):
                raise Rejected("不可跨單位簽核", 403)
            if user in (r.owner, doc.owner):
                raise Rejected("申請人與文件擁有者不可自批", 403)
            if (
                r.status != "pending"
                or r.version != doc.version
                or not allowed(db, doc, r.owner, self.units)
            ):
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
            if approve and self.units:
                from .governance import current, exceptions

                revision, rules = current(db)
                unit = self.units.get(r.owner)
                if unit in rules.restricted_units:
                    db.execute(
                        exceptions.insert().values(
                            ticket=key, unit=unit, revision=revision, state="pending"
                        )
                    )
                    record(db, user, "exception.requested", r.doc, r.version, key)
            return {"status": status}

    def read_version(
        self, db, doc, version, *, internal=False, delivery=False, display=False
    ):
        from . import intake, vault

        if not internal and not delivery:
            scan = intake.check_right(db, doc, version, "preview")
            if scan.get("displayOnly") and not display:
                raise Rejected("此版本禁止索引、模型處理與流程執行", 403)
        reason = None
        data = (
            db.execute(
                select(files).where(files.c.doc == doc, files.c.version == version)
            )
            .mappings()
            .one()
        )
        pointer = db.scalar(
            select(scans.c.object_key).where(
                scans.c.doc == doc, scans.c.version == version
            )
        )
        body = data.body
        if pointer and pointer.startswith("blocks:"):
            if not delivery:
                return None, "stream_only"
            try:
                return vault.open_verified(
                    db, self.bucket, pointer, data.size, data.digest
                ), None
            except Rejected:
                return None, "integrity_error"
        if pointer:
            try:
                if not self.bucket:
                    raise OSError()
                body = self.bucket.read(pointer, data.size)
            except (BotoCoreError, ClientError, OSError):
                reason = "storage_unavailable"
        if reason is None and (
            len(body) != data.size or hashlib.sha256(body).hexdigest() != data.digest
        ):
            reason = "integrity_error"
        return body, reason

    def blocked_transfer(self, db, doc, user, key):
        from .governance import current

        rev, policy = current(db)
        if self.units and self.units.get(user) in policy.restricted_units:
            from .governance import exceptions

            if not db.scalar(
                select(exceptions.c.ticket).where(
                    exceptions.c.ticket == key,
                    exceptions.c.unit == self.units.get(user),
                    exceptions.c.revision == rev,
                    exceptions.c.state == "approved",
                )
            ):
                return True
        scan = db.scalar(
            select(scans.c.result).where(
                scans.c.doc == doc.id, scans.c.version == doc.version
            )
        )
        from .deployment import production
        from .intake import level_rule

        return (
            not scan
            or level_rule(db, scan["level"])["admission"] == "deny"
            or scan.get("revision", 0) != rev
            or (
                production()
                and (
                    scan.get("antivirus") != "clean"
                    or scan.get("rule") not in ("dlp-3", "manual-1")
                )
            )
        )

    def reserve(self, user, key):
        from .security import active, note

        with self.write() as db:
            doc, r = ticket(db, key)
            reason = None
            if r.owner != user:
                reason = "wrong_owner"
            elif active(db, doc.id):
                reason = "security_hold"
                note("access", "block", "held", doc.id, doc.version)
            elif (
                r.status != "approved"
                or r.version != doc.version
                or not allowed(db, doc, user, self.units)
            ):
                reason = "not_approved"
            elif self.blocked_transfer(db, doc, user, key):
                reason = "policy"
            elif r.expires <= time.time():
                reason = "expired"
                db.execute(
                    update(requests)
                    .where(requests.c.id == key)
                    .values(status="expired")
                )
            else:
                body, reason = self.read_version(db, r.doc, r.version, delivery=True)
                if not reason:
                    db.execute(
                        update(requests)
                        .where(requests.c.id == key)
                        .values(status="streaming")
                    )
                    record(db, user, "transfer.started", r.doc, r.version, key)
                    return doc.name, body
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

    def view(self, user, role, catalog_only=False):
        from .security import holds

        d = (
            select(
                docs,
                files.c.size,
                files.c.digest,
                scans.c.result.label("scan"),
                tags.c.labels.label("tags"),
                filing.c.folder,
                filing.c.locked,
                filing.c.trashed,
                select(holds.c.id)
                .where(holds.c.doc == docs.c.id, holds.c.released.is_(None))
                .exists()
                .label("held"),
            )
            .outerjoin(filing, filing.c.doc == docs.c.id)
            .outerjoin(tags, tags.c.doc == docs.c.id)
            .join(
                files, (files.c.doc == docs.c.id) & (files.c.version == docs.c.version)
            )
            .outerjoin(
                scans, (scans.c.doc == docs.c.id) & (scans.c.version == docs.c.version)
            )
        )
        r = select(requests, scans.c.result.label("scan")).outerjoin(
            scans,
            (scans.c.doc == requests.c.doc) & (scans.c.version == requests.c.version),
        )
        if role == "reviewer":
            return dict(user=user, role=role, documents=[], requests=[])
        if role == "manager" and self.units is not None:
            group = [
                name for name, unit in self.units.items() if unit == self.units[user]
            ]
            d = d.where(docs.c.owner.in_(group))
            r = r.where(
                requests.c.owner.in_(group),
                requests.c.doc.in_(select(docs.c.id).where(docs.c.owner.in_(group))),
            )
        if role == "employee":
            shared = (
                select(grants.c.doc)
                .where(
                    grants.c.doc == docs.c.id,
                    grants.c.version == docs.c.version,
                    grants.c.recipient == user,
                )
                .exists()
            )
            if self.units is not None:
                shared = shared & docs.c.owner.in_(
                    [
                        name
                        for name, unit in self.units.items()
                        if unit == self.units[user]
                    ]
                )
            d = d.where((docs.c.owner == user) | shared, filing.c.trashed.is_not(True))
            r = r.where(requests.c.owner == user)
        with self.engine.connect() as db:
            documents = [
                dict(row) for row in db.execute(d.order_by(docs.c.id.desc())).mappings()
            ]
            if role == "employee" and not catalog_only:
                indexed = {
                    r.doc: (r.version, r.model)
                    for r in db.execute(
                        select(index.c.doc, index.c.version, index.c.model)
                        .join(docs, docs.c.id == index.c.doc)
                        .where(docs.c.owner == user, index.c.part == 1)
                    )
                }
                for d in documents:
                    value = indexed.get(d["id"])
                    if value and value[0] == d["version"]:
                        d["index"] = value[1] or "keyword"
            from .intake import level_rule

            policies = {
                lvl: level_rule(db, lvl)
                for lvl in {d["scan"]["level"] for d in documents if d["scan"]}
            }
            for d in documents:
                level = (d["scan"] or {}).get("level")
                rule = policies.get(level, {})
                d["canRead"] = bool(
                    level
                    and level != "L5"
                    and rule.get("preview")
                    and rule.get("admission") != "deny"
                    and not d["held"]
                    and not d["scan"].get("opaque")
                )
                d["canShare"] = bool(
                    level
                    and level != "L5"
                    and rule.get("share")
                    and rule.get("admission") != "deny"
                    and not d["held"]
                )
                if level == "L5" and user != d["owner"]:
                    d.update(
                        name="極機密文件 #" + str(d["id"]),
                        tags=None,
                        scan=dict(level="L5", fields={}, method="盲審", rule="L5"),
                    )
                if user != d["owner"]:
                    d.pop("folder", None)
            if role == "employee":
                documents = [
                    d for d in documents if d["owner"] == user or d["canShare"]
                ]
            if catalog_only:
                return {"documents": documents}
            if role == "employee":
                from .organization import attach_reviews

                attach_reviews(db, documents, user)
                by_id = {d["id"]: d for d in documents if d["owner"] == user}
                for d in by_id.values():
                    d["recipients"] = []
                for grant in db.execute(
                    select(grants).where(grants.c.doc.in_(list(by_id)))
                ).mappings():
                    if by_id[grant.doc]["version"] == grant.version:
                        by_id[grant.doc]["recipients"].append(grant.recipient)
            applications = []
            for row in db.execute(r.order_by(requests.c.id.desc())).mappings():
                item = dict(row)
                del item["nonce"]
                if role == "analyst":
                    del item["purpose"]
                if role != "employee" and (item["scan"] or {}).get("level") == "L5":
                    item["scan"] = dict(level="L5", fields={}, method="盲審", rule="L5")
                    if role == "manager":
                        item["purpose"] = "極機密文件 · 限本人取回"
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
            other = db.execute(
                select(events).where(
                    events.c.doc == first["doc"],
                    events.c.version == first["version"],
                    events.c.kind.in_(
                        [
                            "grant.added",
                            "grant.revoked",
                            "preview.masked",
                            "security.held",
                            "security.released",
                        ]
                    ),
                )
            ).mappings()
            return sorted(
                [dict(published), *rows, *map(dict, other)], key=lambda row: row["id"]
            )


# Each saved graph is immutable. Publication changes visibility, not the snapshot.
workflows = Table(
    "tc_workflow_versions",
    meta,
    Column("id", Integer, primary_key=True),
    Column("owner", String, nullable=False, index=True),
    Column("unit", String, nullable=False),
    Column("parent", Integer),
    Column("spec", JSON, nullable=False),
    Column("digest", String, nullable=False),
    Column("state", String, nullable=False),
    Column("reviewer", String),
    Column("created", Integer, nullable=False),
)
runs = Table(
    "tc_workflow_runs",
    meta,
    Column("job", ForeignKey(jobs.c.id), primary_key=True, autoincrement=False),
    Column("flow", ForeignKey(workflows.c.id), nullable=False),
    Column("revision", Integer, nullable=False),
    Column("source", String, nullable=False),
    Column("timeline", JSON, nullable=False),
    Column("votes", JSON, nullable=False),
    Column("waiting", JSON, nullable=False),
    Column("created", Integer, nullable=False),
)
bindings_flow = Table(
    "tc_workflow_triggers",
    meta,
    Column("actor", String, primary_key=True),
    Column("event", String, primary_key=True),
    Column("folder", String, primary_key=True),
    Column("flow", ForeignKey(workflows.c.id), nullable=False),
)

deliveries = Table(
    "tc_workflow_delivery",
    meta,
    Column("job", ForeignKey(jobs.c.id), primary_key=True, autoincrement=False),
    Column("channel", String, nullable=False),
    Column("destination", String, nullable=False),
    Column("state", String, nullable=False),
    Column("attempt", Integer, nullable=False),
    Column("due", Integer, nullable=False),
)
