"""Document admission. Quarantined objects never appear in the document catalog."""

import hashlib
from contextlib import contextmanager
import logging
import re
from datetime import datetime, timezone
from typing import Literal

from cryptography.exceptions import InvalidSignature
from botocore.exceptions import BotoCoreError, ClientError
from pydantic import BaseModel, Field, StrictBool
from sqlalchemy import (
    JSON,
    Column,
    Integer,
    String,
    Table,
    BigInteger,
    select,
    update,
)

from . import governance, security, vault, fileguard, seal
from .ledger import meta, Rejected, document, scans, record, allowed
from .screen import normalize, instruction
from .media import MEDIA, IMAGES
from . import dlp

LEVELS = ("L1", "L2", "L3", "L4", "L5")
Grade = Literal["L1", "L2", "L3", "L4", "L5"]
DOCUMENT_TYPES = MEDIA | {"txt", "csv", "xlsx", "pdf", "docx", "md"}
issuance = Table(
    "tc_intakes",
    meta,
    Column("id", Integer, primary_key=True),
    Column("owner", String, nullable=False, index=True),
    Column("name", String, nullable=False),
    Column("size", BigInteger, nullable=False),
    Column("digest", String, nullable=False),
    Column("zone", String, nullable=False),
    Column("source", String),
    Column("state", String, nullable=False, index=True),
    Column("doc", Integer),
    Column("base", Integer),
    Column("version", Integer),
    Column("revision", Integer, nullable=False),
    Column("rules", String, nullable=False),
    Column("scan", JSON, nullable=False),
    Column("route", JSON, nullable=False),
    Column("trail", JSON, nullable=False),
    Column("created", String, nullable=False),
)
rules = Table(
    "tc_upload_rules",
    meta,
    Column("id", Integer, primary_key=True),
    Column("scope", String, nullable=False),
    Column("target", String, nullable=False),
    Column("actor", String, nullable=False),
    Column("created", String, nullable=False),
    Column("spec", JSON, nullable=False),
)
notes = Table(
    "tc_conversation",
    meta,
    Column("id", Integer, primary_key=True),
    Column("doc", Integer, nullable=False, index=True),
    Column("version", Integer, nullable=False),
    Column("actor", String, nullable=False),
    Column("created", String, nullable=False),
    Column("body", String, nullable=False),
)


class Rule(BaseModel, extra="forbid"):
    scope: Literal["company", "security", "manager", "level"]
    target: str = Field(default="", max_length=64)
    max_mib: int | None = Field(default=None, ge=1, le=2**40)
    extensions: list[str] = Field(default_factory=list, max_length=100)
    admission: Literal["auto", "security", "dual", "deny"] = "auto"
    preview: StrictBool = True
    share: StrictBool = True
    base: int = Field(ge=0)


class Recheck(BaseModel, extra="forbid"):
    fingerprint: str = Field(pattern="^[a-f0-9]{64}$")


class Vote(Recheck):
    action: Literal["approve", "reject", "cancel"]
    reason: Literal["verified", "manual", "business", "risk", "withdrawn"]


class Comment(BaseModel, extra="forbid"):
    body: str = Field(min_length=1, max_length=1000)


def now():
    return datetime.now(timezone.utc).isoformat()


def check(ok, message, status=403):
    if not ok:
        raise Rejected(message, status)


def digest(value):
    return hashlib.sha256(seal.canonical(value)).hexdigest()


def current(db, scope, target):
    row = (
        db.execute(
            select(rules)
            .where(rules.c.scope == scope, rules.c.target == target)
            .order_by(rules.c.id.desc())
            .limit(1)
        )
        .mappings()
        .first()
    )
    if row:
        return dict(id=row.id, actor=row.actor, created=row.created, **row.spec)
    return dict(
        id=0,
        actor="system",
        created=None,
        scope=scope,
        target=target,
        max_mib=None,
        extensions=[],
        admission="dual" if target == "L5" else "auto",
        preview=target != "L5",
        share=target != "L5",
    )


def level_rule(db, level):
    return current(db, "level", level)


def check_right(db, doc, version, action):
    scan = db.scalar(
        select(scans.c.result).where(scans.c.doc == doc, scans.c.version == version)
    )
    check(scan, "缺少檢測證據")
    level = scan["level"]
    rule = level_rule(db, level)
    check(
        level != "L5" and rule[action] and rule["admission"] != "deny",
        "機密等級政策禁止此操作",
    )
    if action == "preview":
        check(
            not scan.get("opaque")
            and scan.get("revision", 0) == governance.current(db)[0],
            "文件未完整解析或需重新檢測",
        )
    return scan


def limits(db, owner):
    return [
        current(db, "company", ""),
        current(db, "security", owner),
        current(db, "manager", owner),
    ]


def enforce(settings, name, size):
    suffix = name.rpartition(".")[2].casefold() if "." in name else ""
    for rule in settings:
        cap = rule["max_mib"]
        check(not cap or size <= cap * 1024**2, "超過上傳政策的單檔容量", 413)
        check(
            not rule["extensions"] or suffix in rule["extensions"],
            "上傳政策未允許此格式",
        )
        check(rule["admission"] != "deny", "此分級已停止入庫")


def routing(db, owner, name, size, level, manual):
    settings = [*limits(db, owner), level_rule(db, level)]
    enforce(settings, name, size)
    mode = settings[-1]["admission"]
    if level == "L5" or mode == "dual":
        path = ["manager", "reviewer"]
    elif mode == "security" or manual:
        path = ["analyst"]
    else:
        path = []
    return path, digest([item["id"] for item in settings])


def validate_name(name):
    check(
        name.strip() == name
        and 0 < len(name) <= 180
        and name.isprintable()
        and not any(c in name for c in "/\\")
        and name not in (".", ".."),
        "檔名無效或含路徑",
        400,
    )
    check(
        not instruction(normalize(name)) and not dlp.sensitive(normalize(name)),
        "檔名未通過安全檢查",
        422,
    )


def event(actor, role, action, reason):
    return dict(actor=actor, role=role, action=action, reason=reason, at=now())


def fingerprint(row):
    return digest(
        [
            row.id,
            row.digest,
            row.size,
            row.scan,
            row.name,
            row.zone,
            row.owner,
            row.doc,
            row.base,
            row.revision,
            row.rules,
            row.route,
            row.trail,
        ]
    )


def supported_retry(row):
    return (
        row.state == "pending"
        and row.zone == "L4"
        and row.route == ["analyst"]
        and len(row.trail) == 1
        and row.scan.get("opaque")
        and row.scan.get("rule") == "manual-1"
        and row.size <= vault.INSPECTION_LIMIT
        and row.name.rsplit(".", 1)[-1].lower() in MEDIA
    )


def brief(row):
    return dict(
        id=row.id,
        owner=row.owner,
        doc=row.doc,
        version=row.version,
        base=row.base,
        level=row.zone,
        size=row.size,
        sha256=row.digest,
        created=row.created,
        state=row.state,
        revision=row.revision,
        rules=row.rules,
        route=row.route,
        trail=row.trail,
        antivirus=row.scan.get("antivirus", "off"),
        inspection=row.scan.get("method"),
        opaque=row.scan.get("opaque", False),
        fingerprint=fingerprint(row),
        change=row.scan.get("change"),
        chosen=row.scan.get("chosen"),
    )


class Admissions:
    def __init__(self, ledger, roles, key):
        self.ledger, self.roles, self.key = ledger, roles, key

    def same(self, a, b):
        units = self.ledger.units
        return units is None or (a in units and b in units and units[a] == units[b])

    def eligible(self, user, owner, role):
        return (
            user != owner
            and self.roles.get(user) == role
            and owner in self.roles
            and (role != "manager" or self.same(user, owner))
        )

    def can_vote(self, user, row, waiting):
        change = row.scan.get("change")
        if change and len(row.trail) == 1 and change["assignee"] != user:
            return False
        return bool(waiting and self.eligible(user, row.owner, waiting))

    @staticmethod
    def step_payload(row, prior, change):
        # The binding conceals filename and scan details from blind reviewers.
        binding = digest(
            [
                row["id"],
                row["owner"],
                row["name"],
                row["digest"],
                row["size"],
                row["zone"],
                row["base"],
                row["doc"] if row["base"] else None,
                row["revision"],
                row["rules"],
                row["scan"],
                row["route"],
                prior,
            ]
        )
        payload = dict(change, binding=binding)
        if change["action"] == "released":
            payload.update(doc=row["doc"], version=row["version"])
        return payload

    def attest(self, row, prior, change):
        payload = self.step_payload(row, prior, change)
        return dict(payload, signature=seal.sign(payload, self.key)["signature"])

    def verify_trail(self, row):
        prior = []
        for i, item in enumerate(row.trail):
            if (
                row.state == "cancelled"
                and item.get("reason") == "restore"
                and i == len(row.trail) - 1
                and item.get("action") == "cancel"
            ):
                break
            value = dict(item)
            signature = value.pop("signature", None)
            try:
                seal.verify(
                    dict(payload=value, signature=signature), self.key.public_key()
                )
            except (InvalidSignature, ValueError, TypeError):
                raise Rejected("收件歷程簽章失效", 409) from None
            change = {k: value[k] for k in ("actor", "role", "action", "reason", "at")}
            check(
                self.step_payload(row, prior, change) == value,
                "收件歷程與檔案不符",
                409,
            )
            prior.append(item)
        check(prior and prior[0]["action"] == "submitted", "缺少收件證據", 409)
        terminal = {
            "released": "released",
            "cancelled": "cancel",
            "rejected": "reject",
            "blocked": "blocked",
        }
        if row.state == "pending":
            check(
                len(prior) <= len(row.route)
                and all(
                    e["action"] == "approve" and e["role"] == row.route[idx]
                    for idx, e in enumerate(prior[1:])
                ),
                "簽核順序無效",
                409,
            )
        else:
            check(
                row.trail[-1]["action"] == terminal.get(row.state),
                "收件狀態與簽章不符",
                409,
            )

    def policy(self, user, payload):
        role = self.roles[user]
        scope, target = payload.scope, payload.target
        check(
            (role == "analyst" and scope in ("security", "level", "company"))
            or (scope == "manager" and role == "manager" and self.same(user, target)),
            "不可設定此上傳範圍",
        )
        if scope == "level":
            check(target in LEVELS, "分級不存在", 422)
            if target == "L5":
                check(
                    payload.admission in ("dual", "deny")
                    and not payload.preview
                    and not payload.share,
                    "L5 必須雙人盲審，禁止分享與預覽",
                )
        else:
            check(
                (
                    not target
                    if scope == "company"
                    else target in self.roles and target != user
                ),
                "請指定有效的員工",
                422,
            )
            check(
                payload.admission == "auto" and payload.preview and payload.share,
                "放行條件只能由分級政策設定",
                422,
            )
        spec = payload.model_dump(exclude={"base"})
        spec["extensions"] = sorted(
            set(s.lower().lstrip(".") for s in payload.extensions)
        )
        check(
            all(re.fullmatch("[a-z0-9_-]{1,24}", s) for s in spec["extensions"]),
            "副檔名格式無效",
            422,
        )
        with self.ledger.write() as db:
            governance.current(db, True)
            check(
                current(db, scope, target)["id"] == payload.base,
                "政策已更新，請重新載入",
                409,
            )
            db.execute(
                rules.insert().values(
                    scope=scope, target=target, actor=user, created=now(), spec=spec
                )
            )
            return current(db, scope, target)

    def visible(self, user, row):
        role = self.roles[user]
        return (
            user == row.owner
            or role in ("analyst", "reviewer")
            or (role == "manager" and self.same(user, row.owner))
        )

    def view(self, user, personal=False):
        role = self.roles[user]
        personal = personal or role in ("employee", "admin")
        with self.ledger.engine.connect() as db:
            people = (
                sorted(
                    a
                    for a in self.roles.copy()
                    if a != user and (role == "analyst" or self.same(user, a))
                )
                if not personal and role in ("analyst", "manager")
                else []
            )
            settings = limits(db, user) if personal else []
            if not personal and role == "analyst":
                settings = [
                    current(db, "company", ""),
                    *[level_rule(db, level) for level in LEVELS],
                ]
            if role in ("analyst", "manager"):
                scope = "manager" if role == "manager" else "security"
                settings.extend(current(db, scope, a) for a in people)
            stmt = select(issuance)
            if personal:
                stmt = stmt.where(issuance.c.owner == user)
            elif role == "manager":
                stmt = stmt.where(issuance.c.owner.in_([*people, user]))
            rows = []
            for row in db.execute(
                stmt.order_by(
                    (issuance.c.state == "pending").desc(), issuance.c.id.desc()
                )
            ).mappings():
                if row.state != "pending" and len(rows) >= 100:
                    break
                if not self.visible(user, row):
                    continue
                entry = brief(row)
                if personal:
                    entry["name"] = row.name
                    entry["canRecheck"] = bool(supported_retry(row))
                waiting = (
                    row.route[len(row.trail) - 1] if row.state == "pending" else None
                )
                entry.update(
                    waiting=waiting,
                    canReview=self.can_vote(user, row, waiting),
                )
                rows.append(entry)
            response = dict(receipts=rows, settings=settings, people=people)
            if personal:
                from .organization import profiles

                names = dict(db.execute(select(profiles)).tuples().all())
                response["approvers"] = [
                    dict(name=k, label=names.get(k, k), role=v)
                    for k, v in sorted(
                        self.roles.copy().items(),
                        key=lambda pair: (pair[1] != "manager", pair[0]),
                    )
                    if v in ("manager", "analyst") and self.eligible(k, user, v)
                ]
                response["levels"] = {
                    level: {
                        k: v
                        for k, v in level_rule(db, level).items()
                        if k in ("admission", "share", "preview")
                    }
                    for level in LEVELS
                }
                response["publicPrefix"] = governance.current(db)[
                    1
                ].public_prefix.strip()
            return response

    def signed(self, user, key):
        with self.ledger.engine.connect() as db:
            row = (
                db.execute(select(issuance).where(issuance.c.id == key))
                .mappings()
                .first()
            )
            check(row and self.visible(user, row), "無權取得此收據")
            self.verify_trail(row)
            return seal.sign({"schema": "tracecase-intake/1", **brief(row)}, self.key)

    def start(self, owner, name, size, doc, base):
        validate_name(name)
        check(size > 0, "不能上傳空檔案", 400)
        check((doc is None) == (base is None), "升版須同時提供文件及版號", 422)
        with self.ledger.engine.connect() as db:
            enforce(limits(db, owner), name, size)
            if doc is not None:
                row = document(db, doc, editing=True)
                check(
                    row.owner == owner and row.version == base and row.name == name,
                    "文件版本或權限已變更",
                    409,
                )

    def recheck(self, user, key, token):
        with self.ledger.engine.connect() as db:
            row = (
                db.execute(select(issuance).where(issuance.c.id == key))
                .mappings()
                .first()
            )
            check(row and row.owner == user, "無權重新送檢")
            check(
                supported_retry(row) and fingerprint(row) == token,
                "收件狀態已變更或不支援重新送檢",
                409,
            )
            self.verify_trail(row)
            stream = vault.open_verified(
                db, self.ledger.bucket, row.source, row.size, row.digest
            )
        with stream:
            self.start(user, row.name, row.size, row.doc, row.base)
            return self.receive(
                user,
                row.name,
                stream,
                row.size,
                row.digest,
                row.zone,
                row.doc,
                row.base,
                retry=row,
            )

    def receive(
        self, owner, name, stream, size, checksum, grade, doc, base, *, retry=None
    ):
        garbage = []
        with self.ledger.engine.connect() as db:
            revision, policy = governance.current(db)
        stream.seek(0)
        opaque = (
            size > vault.INSPECTION_LIMIT
            or name.rsplit(".", 1)[-1].lower() not in DOCUMENT_TYPES
        )
        if opaque:
            try:
                av = fileguard.antivirus(stream)
            except OSError as exc:
                raise Rejected("防毒服務無法完成掃描", 503) from exc
            if av == "infected":
                security.note("ingest", "block", "malware")
                raise Rejected("防毒檢測未通過", 422)
            check(
                not any(s in normalize(name).lower() for s in policy.terms),
                "檔名命中限制條件",
                422,
            )
            scan = dict(
                antivirus=av,
                preview=[],
                fields={},
                method="人工檢查",
                opaque=True,
                level="L4",
                revision=revision,
                rule="manual-1",
            )
        else:
            scan = self.ledger.assess(
                name, stream.read(), revision, policy, allow_manual=True
            )
        scan["chosen"] = grade
        if grade == "auto":
            grade = "L1"
        detected = scan["level"]
        blocked = not opaque and (
            detected >= policy.hold
            or "疑似提示指令" in scan["fields"]
            or "企業機密詞" in scan["fields"]
        )
        opaque = bool(scan.get("opaque"))
        if opaque:
            grade = max(grade, "L4")
        with self.ledger.write() as db:
            check(
                governance.current(db, True)[0] == revision,
                "檢測政策已更新，請重新上傳",
                409,
            )
            check(owner in self.roles, "帳號已停用")
            if doc is not None:
                old = document(db, doc, editing=True)
                check(
                    old.version == base and old.owner == owner and old.name == name,
                    "文件版本已變更",
                    409,
                )
                prior = db.scalar(
                    select(scans.c.result).where(
                        scans.c.doc == doc, scans.c.version == base
                    )
                )
                check(prior, "缺少基底版本檢測紀錄", 409)
                grade = max(grade, prior["level"])
            grade = max(grade, detected)
            scan.update(level=grade, detected=detected)
            if grade == "L5" or blocked:
                scan["preview"] = []
            path, rule_hash = routing(
                db, owner, name, size, grade, opaque or grade >= policy.hold
            )
            state = "blocked" if blocked else ("pending" if path else "released")
            if retry is not None:
                scan["recheckedFrom"] = retry.id
                check(state == "released", "仍需審核，已保留原收件單", 409)
                old = (
                    db.execute(
                        select(issuance)
                        .where(issuance.c.id == retry.id)
                        .with_for_update()
                    )
                    .mappings()
                    .one()
                )
                check(
                    supported_retry(old)
                    and fingerprint(old) == fingerprint(retry)
                    and old.source == retry.source,
                    "收件狀態已變更",
                    409,
                )
                self.verify_trail(old)
                closed = self.attest(
                    old, old.trail, event(owner, self.roles[owner], "cancel", "recheck")
                )
                garbage = vault.discard(db, old.source)
                db.execute(
                    update(issuance)
                    .where(issuance.c.id == old.id)
                    .values(state="cancelled", trail=[*old.trail, closed], source=None)
                )
            key = None
            if state == "pending":
                key = vault.write(db, self.ledger.bucket, stream, "Q", checksum)
            trail = [
                event(
                    owner,
                    self.roles[owner],
                    "submitted",
                    "recheck" if retry else "upload",
                )
            ]
            entry = dict(
                owner=owner,
                name=name,
                size=size,
                digest=checksum,
                zone=grade,
                doc=doc,
                base=base,
                version=None,
                revision=revision,
                rules=rule_hash,
                state=state,
                scan=scan,
                route=path,
                source=key,
                created=now(),
            )
            if state == "released":
                result = self.commit(db, entry, stream)
                entry.update(doc=result["doc"], version=result["version"])
                trail.append(event("system", "scanner", "released", "policy"))
            elif blocked:
                trail.append(event("system", "scanner", "blocked", "risk"))
            if state != "released":
                security.note(
                    "ingest", "block" if blocked else "flag", "intake_" + state
                )
            receipt = self.issue(db, entry, trail)
        if retry is not None:
            self.cleanup(garbage, retry.id)
        return dict(
            receipt=receipt,
            state=state,
            doc=entry["doc"] if state == "released" else None,
            version=entry["version"],
            level=grade,
            digest=checksum,
            held=state != "released",
        )

    def issue(self, db, entry, trail):
        receipt = db.execute(
            issuance.insert().values(**entry, trail=trail)
        ).inserted_primary_key[0]
        signed = []
        for step in trail:
            signed.append(self.attest(dict(entry, id=receipt), signed, step))
        db.execute(
            update(issuance).where(issuance.c.id == receipt).values(trail=signed)
        )
        return receipt

    def commit(self, db, row, stream):
        stream.seek(0)
        body = stream if row["size"] > vault.INSPECTION_LIMIT else stream.read()
        return self.ledger.publish(
            row["owner"],
            row["name"],
            body,
            row["doc"],
            row["base"],
            expected_revision=row["revision"],
            admission=row,
            transaction=db,
        )

    @contextmanager
    def decision_transaction(self, key):
        # A failed move must not leave an unreferenced copy in a lower zone.
        created = []
        try:
            with self.ledger.write() as db:
                yield db, created
        except BaseException:
            self.cleanup(created, key)
            raise

    def vote(self, user, key, data):
        from . import regrade

        garbage = []
        with self.decision_transaction(key) as (db, created):
            revision, policy = governance.current(db, True)
            row = (
                db.execute(
                    select(issuance).where(issuance.c.id == key).with_for_update()
                )
                .mappings()
                .first()
            )
            check(row and self.visible(user, row), "無權存取")
            check(
                row.state == "pending" and fingerprint(row) == data.fingerprint,
                "此收據已處理或簽核步驟已變更",
                409,
            )
            self.verify_trail(row)
            change = row.scan.get("change")
            trail = list(row.trail)
            role = self.roles[user]
            if data.action == "cancel":
                check(
                    user == row.owner and data.reason == "withdrawn", "僅上傳者可撤回"
                )
            else:
                check(
                    self.can_vote(user, row, row.route[len(trail) - 1]),
                    "無權處理此關卡",
                )
            if data.action == "approve":
                check(
                    data.reason in ("business", "manual", "verified")
                    and (not row.scan.get("opaque") or data.reason == "manual"),
                    "須明確確認人工查核",
                    422,
                )
                check(row.revision == revision, "安全政策已變更，請撤回後重新上傳", 409)
                if change:
                    path, rule_hash = regrade.verify(db, self, row, revision, policy)
                else:
                    path, rule_hash = routing(
                        db,
                        row.owner,
                        row.name,
                        row.size,
                        row.zone,
                        row.scan.get("opaque", False) or row.zone >= policy.hold,
                    )
                check(
                    row.rules == rule_hash and path == row.route,
                    "上傳政策已變更，請重新上傳",
                    409,
                )
                for v in trail[1:]:
                    check(
                        self.eligible(v["actor"], row.owner, v["role"])
                        and v["actor"] != user,
                        "既有簽核權限已失效",
                    )
            else:
                check(data.reason in ("risk", "withdrawn"), "請指定退回原因", 422)
            trail.append(
                self.attest(row, trail, event(user, role, data.action, data.reason))
            )
            values = dict(
                state="pending"
                if data.action == "approve"
                else ("cancelled" if data.action == "cancel" else "rejected"),
                trail=trail,
            )
            if data.action == "approve" and len(trail) - 1 == len(row.route):
                if change:
                    garbage = regrade.apply(db, self, row, user, created)
                    result = dict(doc=row.doc, version=row.base)
                else:
                    with vault.open_verified(
                        db, self.ledger.bucket, row.source, row.size, row.digest
                    ) as stream:
                        result = self.commit(db, row, stream)
                values.update(
                    state="released", doc=result["doc"], version=result["version"]
                )
                trail.append(
                    self.attest(
                        {**row, **values},
                        trail,
                        event("system", "gateway", "released", "approved"),
                    )
                )
            if values["state"] != "pending" and not change:
                garbage = vault.discard(db, row.source)
                values["source"] = None
            db.execute(update(issuance).where(issuance.c.id == key).values(**values))
        self.cleanup(garbage, key)
        return dict(
            state=values["state"], doc=values.get("doc"), version=values.get("version")
        )

    def cleanup(self, garbage, key):
        for pointer in garbage:
            try:
                self.ledger.bucket.remove(pointer)
            except (BotoCoreError, ClientError, OSError):
                logging.error("Storage cleanup failed for receipt %s", key)

    def conversation(self, user, doc, version, body=None):
        with self.ledger.write() as db:
            row = document(db, doc)
            check(
                allowed(db, row, user, self.ledger.units) and row.version == version,
                "無權存取此版本",
            )
            check_right(db, doc, version, "preview")
            if body is not None:
                clean = security.checked(
                    body, "input", doc, version, governance.current(db)[1]
                ).strip()
                check(
                    clean and clean == normalize(body).strip(),
                    "留言不可包含敏感欄位",
                    422,
                )
                db.execute(
                    notes.insert().values(
                        doc=doc, version=version, actor=user, created=now(), body=clean
                    )
                )
            record(
                db,
                user,
                "conversation.posted" if body else "conversation.read",
                doc,
                version,
            )
            return [
                dict(x)
                for x in db.execute(
                    select(notes)
                    .where(notes.c.doc == doc, notes.c.version == version)
                    .order_by(notes.c.id.desc())
                    .limit(100)
                ).mappings()
            ]

    def reader(self, user, doc, version, page):
        from .inspection import inspect

        with self.ledger.write() as db:
            row = document(db, doc)
            check(
                allowed(db, row, user, self.ledger.units) and row.version == version,
                "無權閱讀此版本",
            )
            scan = check_right(db, doc, version, "preview")
            body, error = self.ledger.read_version(db, doc, version, display=True)
            check(not error, "文件完整性驗證失敗", 409)
            rev, policy = governance.current(db)
        image = None
        ext = row.name.rsplit(".", 1)[-1].lower()
        legacy_preview = scan.get("recheckedFrom") and scan.get("detected") in (
            "L1",
            "L2",
        )
        if (
            ext in IMAGES
            and (scan["level"] <= "L2" or legacy_preview)
            and not scan["fields"]
        ):
            image = inspect(row.name, body, thumbnail=True).get("image")
            check(image, "無法產生圖片預覽", 422)
            content = "圖片預覽"
        elif row.name.lower().endswith((".csv", ".txt", ".md")):
            content = body.decode("utf-8-sig")
        else:
            content = inspect(row.name, body, extract=True).get("text")
        check(content, "目前無法顯示完整文字，請申請下載", 422)
        if image:
            masked = content
        elif scan.get("displayOnly"):
            masked, fields, _ = dlp.analyze(content, policy)
            check(
                set(fields) <= {"疑似提示指令", "PERSON"}
                and not instruction(normalize(content))
                and hashlib.sha256(masked.encode()).hexdigest()
                == scan.get("displayDigest"),
                "檢測結果已變更，請重新檢測",
                409,
            )
        else:
            masked = security.checked(content, "preview", doc, version, policy)
        start = (page - 1) * 3500
        check(0 <= start < len(masked), "頁碼不存在", 404)
        with self.ledger.write() as db:
            check(governance.current(db, True)[0] == rev, "策略已更新", 409)
            latest = document(db, doc)
            check(
                allowed(db, latest, user, self.ledger.units)
                and latest.version == version,
                "閱讀權限已變更",
            )
            check(
                check_right(db, doc, version, "preview") == scan,
                "檢測已更新，請重新整理",
                409,
            )
            record(db, user, "reader.opened", doc, version, reason=str(page))
        return dict(
            text=masked[start : start + 3500],
            image=image,
            page=page,
            pages=(len(masked) + 3499) // 3500,
            watermark=f"{user} · DOC-{doc} v{version} · {now()}",
        )
