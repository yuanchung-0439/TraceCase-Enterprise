"""Local query expansion, access-scoped catalog and HTTP audit trail."""

import json
import re
from datetime import datetime, timezone

import httpx
from guard.ollama import endpoint
from sqlalchemy import Column, Integer, String, Table, delete, select

from . import security
from engine.screen import normalize, redact, secret, instruction
from .ledger import Rejected, document, meta, record, tags

audit = Table(
    "tc_http_log",
    meta,
    Column("id", Integer, primary_key=True),
    Column("at", String, nullable=False),
    Column("actor", String, nullable=False),
    Column("method", String, nullable=False),
    Column("route", String, nullable=False),
    Column("target", String, nullable=False),
    Column("status", Integer, nullable=False),
    Column("ms", Integer, nullable=False),
)
GROUPS = {
    "payroll": ["薪資", "薪水", "薪酬", "payroll", "salary"],
    "pii": ["身分證", "手機", "電話", "電子郵件", "email", "個資"],
    "finance": ["財報", "預算", "budget", "報表", "財務", "結算", "月結"],
    "contract": ["合約", "合同", "contract", "契約"],
}


def expand(question, model):
    normalized = question.strip().lower()
    group = next(
        (k for k, values in GROUPS.items() if any(v in normalized for v in values)),
        "other",
    )
    level = next(
        (v for v in ["L5", "L4", "L3", "L2", "L1"] if v.lower() in normalized), ""
    )
    ext = next((v for v in ["xlsx", "csv", "pdf", "txt"] if v in normalized), "")
    term = re.sub(
        r"請|幫我|查詢|搜尋|找出|找|所有|有關|最新|相關|檔案|文件|表格|下載|的|[ ？?]",
        "",
        normalized,
    )
    for part in [level.lower(), ext]:
        term = term.replace(part, "")
    rule = dict(
        group=group,
        level=level,
        ext=ext,
        term=term if group == "other" else "",
        mode="rules",
    )
    if not model:
        return rule
    schema = {
        "type": "object",
        "additionalProperties": False,
        "required": ["group", "term", "level", "ext"],
        "properties": {
            "group": {"type": "string", "enum": [*GROUPS, "other"]},
            "term": {"type": "string"},
            "level": {"type": "string", "enum": ["", "L1", "L2", "L3", "L4", "L5"]},
            "ext": {"type": "string", "enum": ["", "pdf", "txt", "xlsx", "csv"]},
        },
    }
    try:
        with httpx.Client(timeout=35, trust_env=False) as client:
            r = client.post(
                endpoint("chat"),
                json=dict(
                    model=model,
                    stream=False,
                    format=schema,
                    options={"temperature": 0},
                    messages=[
                        dict(
                            role="system",
                            content="從問題抽取查找文件的條件。薪資選 payroll，個資選 pii，財務選 finance，合約選 contract，其他選 other。term 只填額外的檔名或標籤關鍵字。未提及的條件填空字串。僅輸出 JSON。",
                        ),
                        dict(role="user", content=question),
                    ],
                ),
            )
            r.raise_for_status()
            draft = json.loads(r.json()["message"]["content"])
        if (
            isinstance(draft, dict)
            and set(draft) == set(schema["required"])
            and all(
                isinstance(draft[k], str) and draft[k] in enum["enum"]
                for k, enum in schema["properties"].items()
                if k != "term"
            )
            and isinstance(draft["term"], str)
            and len(draft["term"]) <= 80
            and not secret(normalize(draft["term"]))
            and not instruction(normalize(draft["term"]))
            and redact(normalize(draft["term"])) == draft["term"]
            and (
                not draft["term"]
                or security.checked(draft["term"], "output") == draft["term"]
            )
        ):
            if group != "other" and draft["group"] == "other":
                draft["group"] = group
            if any(draft.values()) and (
                draft["group"] != "other"
                or draft["term"]
                or draft["level"]
                or draft["ext"]
            ):
                return dict(draft, mode="model")
        rule["mode"] = "rejected"
    except (ValueError, KeyError, TypeError, httpx.HTTPError):
        rule["mode"] = "offline"
    return rule


def search(ledger, user, question, model):
    filters = expand(question, model)
    security.note(
        "output",
        "flag" if filters["mode"] in ("rejected", "offline") else "allow",
        filters["mode"],
    )
    terms = GROUPS.get(filters["group"], [])
    word = filters["term"].strip().lower()
    if terms and any(w in word for w in terms):
        word = ""
    rows = ledger.view(user, "employee", catalog_only=True)["documents"]
    results = []
    for row in rows:
        scan = row["scan"] or {}
        haystack = " ".join(
            [row["name"], row.get("tags") or "", *scan.get("fields", {})]
        ).lower()
        if filters["level"] and scan.get("level") != filters["level"]:
            continue
        if filters["ext"] and not row["name"].lower().endswith("." + filters["ext"]):
            continue
        if terms and not any(w in haystack for w in terms):
            continue
        if word and word not in haystack:
            continue
        results.append(
            dict(
                id=row["id"],
                name=row["name"],
                version=row["version"],
                level=scan.get("level"),
                tags=row.get("tags") or "",
            )
        )
    return dict(filters=filters, hits=results)


def label(ledger, user, doc, version, labels):
    with ledger.write() as db:
        row = document(db, doc)
        if row.owner != user:
            raise Rejected("僅擁有者可管理標籤", 403)
        if row.version != version:
            raise Rejected("版本已更新")
        db.execute(delete(tags).where(tags.c.doc == doc))
        db.execute(tags.insert().values(doc=doc, labels=labels.strip()))
        record(db, user, "tags.changed", doc, version)
        from .workflows import trigger

        trigger(db, user, doc, version, "tagged")
        return dict(tags=labels.strip())


def log_request(ledger, scope, status, ms):
    route = scope.get("route")
    if not route:
        return
    params = scope.get("path_params", {})
    with ledger.write() as db:
        security.save(db, scope, status)
        db.execute(
            audit.insert().values(
                at=datetime.now(timezone.utc).isoformat(),
                actor=scope.get("actor", "anonymous"),
                method=scope["method"],
                route=route.path,
                target=" ".join(
                    f"{k}={v}" for k, v in params.items() if str(v).isdigit()
                )[:120],
                status=status,
                ms=ms,
            )
        )


def recent(ledger, denied):
    query = select(audit).order_by(audit.c.id.desc()).limit(100)
    if denied:
        query = query.where(audit.c.status >= 400)
    with ledger.engine.connect() as db:
        return [dict(row) for row in db.execute(query).mappings()]
