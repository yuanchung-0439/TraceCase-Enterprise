"""Owner-scoped passage retrieval. Document text is never stored in the index."""

import hashlib
import math
import re
import struct
import unicodedata

import httpx
from guard.ollama import endpoint
from sqlalchemy import (
    delete,
    select,
)

from engine.inspection import inspect
from .security import passage, note
from .ledger import Rejected, docs, document, index, record


def tokens(text):
    text = unicodedata.normalize("NFKC", text).casefold()
    words = set()
    for word in re.findall(r"[一-鿿]+|[a-z0-9_]+", text):
        if len(word) >= 2 and "一" <= word[0] <= "鿿":
            words.update(word[i : i + 2] for i in range(len(word) - 1))
        else:
            words.add(word)
    return sorted(hashlib.sha256(w.encode()).hexdigest()[:24] for w in words)


def embed(model, chunks):
    try:
        vectors = []
        with httpx.Client(timeout=60, trust_env=False) as client:
            for pos in range(0, len(chunks), 8):
                batch = chunks[pos : pos + 8]
                response = client.post(
                    endpoint("embed"),
                    json=dict(model=model, input=batch, truncate=False),
                )
                response.raise_for_status()
                data = response.json()["embeddings"]
                if len(data) != len(batch):
                    raise ValueError()
                for row in data:
                    if not 1 <= len(row) <= 8192:
                        raise ValueError()
                    norm = math.sqrt(sum(v * v for v in row))
                    if not math.isfinite(norm) or not norm:
                        raise ValueError()
                    vectors.append(
                        struct.pack(f"<{len(row)}f", *(v / norm for v in row))
                    )
        return vectors
    except (httpx.HTTPError, TypeError, ValueError, KeyError, OverflowError) as exc:
        raise Rejected("本機嵌入模型無法處理此請求", 503) from exc


def owner(db, user, doc, version):
    row = document(db, doc)
    if row.owner != user:
        raise Rejected("只有擁有者能管理內文索引", 403)
    if row.version != version:
        raise Rejected("文件已升版，請重新整理")
    return row


def build(ledger, user, doc, version, model, remove=False):
    if not remove:
        with ledger.write() as db:
            row = owner(db, user, doc, version)
            body, reason = ledger.read_version(db, doc, version)
            if reason:
                raise Rejected("無法驗證文件")
        text = inspect(row.name, body, extract=True).get("text")
        if not text:
            raise Rejected("無法完整取出內文或超過 48,000 字", 422)
        text = passage(text, doc, version)
        parts = [text[i : i + 900] for i in range(0, max(1, len(text) - 100), 800)]
        vectors = embed(model, parts) if model else [b""] * len(parts)
        rows = [
            dict(
                doc=doc,
                version=version,
                part=i,
                model=model or "",
                terms=tokens(part),
                vector=vectors[i - 1],
            )
            for i, part in enumerate(parts, 1)
        ]
    with ledger.write() as db:
        owner(db, user, doc, version)
        from . import security, governance

        ctx = security.trace.get()
        if (
            not remove
            and ctx
            and ctx.get("revision") != governance.current(db, True)[0]
        ):
            raise Rejected("策略已更新，請重新索引")
        db.execute(delete(index).where(index.c.doc == doc))
        if not remove:
            db.execute(index.insert(), rows)
        note("retrieval", "allow", "removed" if remove else "indexed", doc, version)
        record(db, user, "index.removed" if remove else "index.created", doc, version)
    return dict(parts=0 if remove else len(rows), model=None if remove else model)


def retrieve(ledger, user, question, mode, model):
    query = set(tokens(question))
    if not query:
        raise Rejected("請輸入中英文關鍵字或數字", 422)
    vector = None
    if mode == "semantic":
        if not model:
            raise Rejected("未啟用本機嵌入模型", 503)
        raw = embed(model, [question])[0]
        vector = struct.unpack(f"<{len(raw) // 4}f", raw)
    # Restrict rows in SQL after inference. A preview grant is not a content grant.
    statement = (
        select(index, docs.c.name)
        .join(docs, (docs.c.id == index.c.doc) & (docs.c.version == index.c.version))
        .where(docs.c.owner == user)
    )
    from .intake import check_right
    hits, access = {}, {}
    with ledger.engine.connect() as db:
        for row in db.execute(statement).mappings():
            if row.doc not in access:
                try:
                    check_right(db, row.doc, row.version, "preview")
                except Rejected:
                    access[row.doc] = False
                else:
                    access[row.doc] = True
            if not access[row.doc]:
                continue
            overlap = len(query.intersection(row.terms)) / len(query)
            if vector is not None:
                if row.model != model or len(row.vector) != len(raw):
                    continue
                stored = struct.unpack(f"<{len(vector)}f", row.vector)
                score = sum(x * y for x, y in zip(vector, stored))
                if score < 0.35:
                    continue
            else:
                if overlap < 1:
                    continue
                score = overlap
            if row.doc not in hits or hits[row.doc]["score"] < score:
                hits[row.doc] = dict(
                    id=row.doc,
                    name=row.name,
                    version=row.version,
                    part=row.part,
                    score=round(score, 4),
                )
    return dict(
        filters=dict(mode=mode, term=question),
        hits=sorted(hits.values(), key=lambda h: (-h["score"], h["id"]))[:30],
    )
