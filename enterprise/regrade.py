"""Signed, version-bound changes to the protection of a stored document."""

from botocore.exceptions import BotoCoreError, ClientError
from pydantic import BaseModel, Field
from sqlalchemy import select, update

from . import governance, security, vault
from .intake import (
    Grade,
    check,
    digest,
    event,
    issuance,
    level_rule,
    now,
    routing,
)
from .ledger import (
    Rejected,
    document,
    files,
    previews,
    record,
    scans,
)


class Proposal(BaseModel, extra="forbid"):
    current: Grade
    target: Grade
    assignee: str = Field(min_length=1, max_length=64)


def source(db, doc, version):
    return db.execute(
        select(scans.c.result, scans.c.object_key, files.c.size, files.c.digest)
        .join(
            files, (scans.c.doc == files.c.doc) & (scans.c.version == files.c.version)
        )
        .where(scans.c.doc == doc, scans.c.version == version)
    ).one()


def plan(db, drive, row, stored, target, assigned, revision, policy):
    scan = stored.result
    before = scan["level"]
    check(scan.get("revision") == revision, "請先由資安人員複檢目前版本", 409)
    check(target != before, "請選擇不同的防禦等級", 422)
    floor = scan.get("detected", before)
    check(target >= floor, "不能低於內容檢測下限 " + floor)
    actor_role = drive.roles.get(assigned)
    check(
        actor_role in ("manager", "analyst")
        and drive.eligible(assigned, row.owner, actor_role),
        "請指定其他同部門主管或資安人員",
    )
    path, policy_hash = routing(
        db,
        row.owner,
        row.name,
        stored.size,
        target,
        scan.get("opaque") or target >= policy.hold,
    )
    old = level_rule(db, before)
    check(old["admission"] != "deny", "來源分級已暫停存取")
    if "L5" in (before, target):
        check(actor_role == "manager", "涉及極機密須由主管和獨立稽核覆核")
        check("analyst" not in path or scan.get("opaque"), "目標政策與盲審不相容")
        steps = ["manager", "reviewer"]
    else:
        steps = [actor_role]
        if old["admission"] == "security" or before >= policy.hold:
            steps.append("analyst")
        if old["admission"] == "dual":
            steps.extend(["manager", "reviewer"])
        steps.extend(path)
        steps = list(dict.fromkeys(steps))
    return steps, digest(
        [policy_hash, old["id"], stored.result, stored.digest, assigned, actor_role]
    )


def submit(drive, user, doc, version, proposal):
    with drive.ledger.write() as db:
        revision, policy = governance.current(db, True)
        row = document(db, doc, editing=True)
        check(row.owner == user, "限文件擁有者申請調級")
        check(row.version == version, "版本已更新", 409)
        stored = source(db, doc, version)
        check(stored.result["level"] == proposal.current, "分級已變更", 409)
        pending = db.scalars(
            select(issuance.c.scan).where(
                issuance.c.doc == doc,
                issuance.c.base == version,
                issuance.c.state == "pending",
            )
        )
        check(not any(s.get("change") for s in pending), "此版本已有調級申請", 409)
        steps, rules = plan(
            db, drive, row, stored, proposal.target, proposal.assignee, revision, policy
        )
        scan = dict(stored.result, change=proposal.model_dump(), level=proposal.target)
        entry = dict(
            owner=user,
            name=row.name,
            doc=doc,
            base=version,
            version=version,
            size=stored.size,
            digest=stored.digest,
            zone=proposal.target,
            revision=revision,
            rules=rules,
            route=steps,
            scan=scan,
            created=now(),
            source=None,
            state="pending",
        )
        key = drive.issue(
            db, entry, [event(user, drive.roles[user], "submitted", "regrade")]
        )
        record(db, user, "protection.requested", doc, version, reason=str(key))
    return dict(receipt=key, state="pending", route=steps)


def verify(db, drive, receipt, revision, policy):
    row = document(db, receipt.doc, editing=True)
    check(
        row.version == receipt.base and row.owner == receipt.owner,
        "版本或擁有者已變更",
        409,
    )
    stored = source(db, receipt.doc, receipt.base)
    change = receipt.scan["change"]
    check(
        stored.result["level"] == change["current"] and stored.digest == receipt.digest,
        "文件或分級已變更",
        409,
    )
    return plan(
        db, drive, row, stored, receipt.zone, change["assignee"], revision, policy
    )


def relocate(db, ledger, row, stored, created):
    """Verify the destination before switching the pointer to the new zone."""
    body, error = ledger.read_version(db, row.doc, row.base, delivery=True)
    check(not error, "無法驗證來源文件", 409)
    old = stored.object_key
    try:
        if hasattr(body, "read"):
            with body:
                new = vault.write(
                    db, ledger.bucket, body, row.zone, stored.digest, created=created
                )
            with vault.open_verified(
                db, ledger.bucket, new, stored.size, stored.digest
            ):
                pass
            return new, vault.discard(db, old)
        if not ledger.bucket:
            return None, []
        new = ledger.bucket.put(body, row.zone)
        created.append(new)
        check(ledger.bucket.read(new, stored.size) == body, "目的分區驗證失敗", 503)
        db.execute(
            update(files)
            .where(files.c.doc == row.doc, files.c.version == row.base)
            .values(body=b"")
        )
        return new, [old] if old else []
    except (OSError, BotoCoreError, ClientError):
        raise Rejected("防護分區轉移失敗", 503) from None


def apply(db, drive, row, user, created):
    stored = source(db, row.doc, row.base)
    pointer, garbage = relocate(db, drive.ledger, row, stored, created)
    result = dict(stored.result, level=row.zone, protectionReceipt=row.id)
    db.execute(
        update(scans)
        .where(scans.c.doc == row.doc, scans.c.version == row.base)
        .values(result=result, object_key=pointer)
    )
    if row.zone == "L5":
        db.execute(
            update(previews)
            .where(previews.c.doc == row.doc, previews.c.version == row.base)
            .values(lines=[])
        )
    security.invalidate(db, user, row.doc, "protection_changed")
    record(db, user, "protection.changed", row.doc, row.base, reason=str(row.id))
    return garbage
