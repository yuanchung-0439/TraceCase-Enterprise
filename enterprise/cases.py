"""Alert queue and independently reviewed, signed investigation snapshots."""

from datetime import datetime, timezone

from cryptography.exceptions import InvalidSignature
from sqlalchemy import select, update

from .ledger import Rejected, alerts, cases, events, files, scans, ticket
from .query import execute
from .seal import sign, verify


class Docket:
    def __init__(self, ledger, key):
        self.ledger = ledger
        self.key = key

    def checked(self, envelope, number):
        try:
            item = verify(envelope, self.key.public_key())
            if item["case"] != number:
                raise ValueError()
            return item
        except (InvalidSignature, KeyError, TypeError, ValueError) as exc:
            raise Rejected("案件簽章不符，已停止操作") from exc

    def queue(self, reviewer):
        query = (
            select(
                alerts.c.rule,
                events.c.id,
                events.c.at,
                events.c.actor,
                events.c.ticket,
                cases.c.envelope,
            )
            .select_from(alerts.join(events).outerjoin(cases))
            .order_by(events.c.id.desc())
        )
        with self.ledger.engine.connect() as db:
            rows = []
            for row in db.execute(query).mappings():
                item = dict(row)
                envelope = item.pop("envelope")
                state = self.checked(envelope, row.id)["state"] if envelope else "new"
                if not reviewer or state in ("submitted", "closed"):
                    rows.append(dict(item, state=state))
            return rows

    def get(self, number, reviewer=False, export=False):
        with self.ledger.engine.connect() as db:
            envelope = db.scalar(select(cases.c.envelope).where(cases.c.id == number))
            if not envelope:
                raise Rejected("未建立案件", 404)
            item = self.checked(envelope, number)
            if reviewer and item["state"] not in ("submitted", "closed"):
                raise Rejected("尚未送審", 403)
            if export and item["state"] != "closed":
                raise Rejected("案件尚未結案")
            return envelope if export else item

    def snapshot(self, db, alert):
        trigger = (
            db.execute(select(events).where(events.c.id == alert.id)).mappings().one()
        )
        _, req = ticket(db, trigger.ticket)
        same = (events.c.doc == req.doc) & (events.c.version == req.version)
        scope = (
            (events.c.ticket == req.id)
            | (
                same
                & (
                    events.c.kind.in_(
                        [
                            "version.published",
                            "preview.masked",
                            "grant.added",
                            "grant.revoked",
                        ]
                    )
                )
            )
            | events.c.id.in_(alert.linked)
        )
        rows = [
            dict(r)
            for r in db.execute(
                select(events).where(scope).order_by(events.c.id)
            ).mappings()
        ]
        digest = db.scalar(
            select(files.c.digest).where(
                files.c.doc == req.doc, files.c.version == req.version
            )
        )
        scan = db.scalar(
            select(scans.c.result).where(
                scans.c.doc == req.doc, scans.c.version == req.version
            )
        )
        if scan and scan.get("level") == "L5":
            scan = dict(level="L5", fields={}, method="盲審", rule="L5")
        return dict(
            schema="tracecase/1",
            case=trigger.id,
            rule=alert.rule,
            ticket=req.id,
            doc=req.doc,
            version=req.version,
            digest=digest,
            scan=scan,
            events=rows,
            history=[],
        )

    def change(self, number, user, role, action, note, revision, query=None):
        transitions = {
            "open": ("analyst", ("new",), "open"),
            "submit": ("analyst", ("open", "returned"), "submitted"),
            "return": ("reviewer", ("submitted",), "returned"),
            "close": ("reviewer", ("submitted",), "closed"),
        }
        needed, states, target = transitions[action]
        if role != needed:
            raise Rejected("權限不足", 403)
        if action != "open" and len(note.strip()) < 2:
            raise Rejected("請填寫調查或覆核意見", 422)
        with self.ledger.write() as db:
            alert = (
                db.execute(
                    select(alerts).where(alerts.c.id == number).with_for_update()
                )
                .mappings()
                .first()
            )
            if not alert:
                raise Rejected("找不到告警", 404)
            previous = db.scalar(select(cases.c.envelope).where(cases.c.id == number))
            item = (
                self.checked(previous, number)
                if previous
                else {"state": "new", "history": []}
            )
            if item["state"] not in states or revision != len(item["history"]):
                raise Rejected("案件已異動，請重新整理")
            if not previous:
                item = self.snapshot(db, alert)
            if role == "reviewer" and any(
                h["actor"] == user and h["action"] == "submit" for h in item["history"]
            ):
                raise Rejected("不可自行覆核", 403)
            item["history"].append(
                dict(
                    actor=user,
                    action=action,
                    note=note.strip(),
                    at=datetime.now(timezone.utc).isoformat(),
                )
            )
            if action == "submit":
                run = execute(item, **(query or dict(group="all", actor="")))
                if not run["citations"]:
                    raise Rejected("請引用至少一筆事件", 422)
                item["history"][-1]["query"] = run
            item["state"] = target
            envelope = sign(item, self.key)
            if previous:
                db.execute(
                    update(cases).where(cases.c.id == number).values(envelope=envelope)
                )
            else:
                db.execute(cases.insert().values(id=number, envelope=envelope))
            return item
