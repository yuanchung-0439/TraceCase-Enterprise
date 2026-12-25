"""Hand everything over to the new platform. Reads the database and the bucket, writes neither."""

import argparse
from datetime import datetime, timezone
import hashlib
from io import BytesIO
import json
import os
from pathlib import Path
import shutil
import sys

from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from sqlalchemy import create_engine, event, func, select

from . import intake, organization, policies, seal
from .ledger import (
    Ledger,
    Rejected,
    accounts,
    allowed,
    bindings,
    cases,
    docs,
    events,
    files,
    filing,
    grants,
    index,
    jobs,
    meta,
    requests,
    scans,
    tags,
)
from .security import holds
from .storage import Bucket

SCHEMA = "tracecase-export/1"
LEFT = dict(
    shares=grants,
    requests=requests,
    comments=intake.notes,
    tags=tags,
    peerReviews=organization.reviews,
    delegations=policies.delegates,
    edits=jobs,
    searchPassages=index,
    workflows=meta.tables["tc_workflow_versions"],
)


class Source:
    """The part of the ledger that opens files, without its start-up changes to the database."""

    read = Ledger.read_version

    def __init__(self, bucket):
        self.bucket = bucket


def opened(url):
    """One unchanging view of the database that refuses writes."""
    if url.startswith("sqlite"):
        engine = create_engine(url)

        @event.listens_for(engine, "connect")
        def connect(raw, _):
            raw.isolation_level = None
            raw.execute("pragma query_only=on")

        db = engine.connect()
        db.exec_driver_sql("begin")
        return db
    return (
        create_engine(url)
        .connect()
        .execution_options(isolation_level="REPEATABLE READ", postgresql_readonly=True)
    )


def people(db, directory):
    labels = dict(db.execute(select(organization.profiles)).tuples().all())
    for row in db.execute(select(accounts).order_by(accounts.c.name)).mappings():
        yield dict(
            login=row.name,
            name=labels.get(row.name, row.name),
            unit=row.unit,
            role=row.role,
            active=row.active,
            subject=None,
        )
    bound = db.execute(select(bindings).order_by(bindings.c.account)).mappings().all()
    # Accounts can be removed while their documents stay.
    owners = select(docs.c.owner).distinct().order_by(docs.c.owner)
    for owner in db.scalars(
        owners.where(
            docs.c.owner.not_in(select(accounts.c.name)),
            docs.c.owner.not_in(select(bindings.c.account)),
        )
    ):
        yield dict(
            login=owner,
            name=labels.get(owner, owner),
            unit=None,
            role=None,
            active=False,
            subject=None,
        )
    if not bound:
        return
    if not directory:
        raise ValueError("這個平台使用企業目錄登入，請以 --directory 指定帳號設定檔")
    config = json.loads(Path(directory).read_text())
    known = {
        hashlib.sha256(json.dumps([config["issuer"], sub]).encode()).hexdigest(): sub
        for sub in config["accounts"]
    }
    for row in bound:
        sub = known.get(row.subject)
        yield dict(
            login=row.account,
            name=labels.get(row.account, row.account),
            unit=row.unit,
            role=row.role,
            # Someone taken out of the directory keeps their documents but cannot sign in.
            active=sub is not None and row.role is not None,
            subject=sub and dict(issuer=config["issuer"], sub=sub),
        )


def store(body, folder):
    """Copy one opened version in and return its digest and size."""
    digest, size = hashlib.sha256(), 0
    partial = folder / "partial"
    with partial.open("wb") as out:
        while chunk := body.read(1 << 20):
            digest.update(chunk)
            size += len(chunk)
            out.write(chunk)
        out.flush()
        os.fsync(out.fileno())
    partial.replace(folder / digest.hexdigest())
    return digest.hexdigest(), size


def content(db, source, doc, version):
    body, reason = source.read(db, doc, version, delivery=True)
    if reason:
        raise Rejected(reason)
    return BytesIO(body) if isinstance(body, bytes) else body


def document(db, source, row, units, folder):
    """The record for the package, or the reason it stays behind."""
    versions = (
        db.execute(
            select(
                files.c.version,
                files.c.digest,
                files.c.size,
                scans.c.result,
                select(func.min(events.c.at))
                .where(events.c.doc == files.c.doc, events.c.version == files.c.version)
                .scalar_subquery()
                .label("at"),
            )
            .join_from(
                files,
                scans,
                (scans.c.doc == files.c.doc) & (scans.c.version == files.c.version),
                isouter=True,
            )
            .where(files.c.doc == row.id)
            .order_by(files.c.version)
        )
        .mappings()
        .all()
    )
    if any((v.result or {}).get("level") == "L5" for v in versions):
        return "L5"
    if db.scalar(
        select(holds.c.id).where(holds.c.doc == row.id, holds.c.released.is_(None))
    ):
        return "held"
    if not versions or not all(v.result for v in versions):
        return "unreadable"
    for v in versions:
        try:
            with content(db, source, row.id, v.version) as body:
                if store(body, folder) != (v.digest, v.size):
                    return "unreadable"
        except Rejected:
            return "unreadable"
    status = db.execute(select(filing).where(filing.c.doc == row.id)).mappings().first()
    trashed = bool(status and status.trashed)
    recipients = db.scalars(
        select(grants.c.recipient).where(
            grants.c.doc == row.id, grants.c.version == row.version
        )
    )
    return dict(
        id=row.id,
        owner=row.owner,
        name=row.name,
        folder=status.folder if status else "",
        locked=bool(status and status.locked),
        trashed=trashed,
        version=row.version,
        readers=sorted(
            {row.owner}
            | {
                r
                for r in recipients
                if not trashed and r in units and allowed(db, row, r, units)
            }
        ),
        versions=[
            dict(
                number=v.version,
                sha256=v.digest,
                size=v.size,
                level=v.result["level"],
                opaque=bool(v.result.get("opaque")),
                findings=v.result,
                at=v.at,
            )
            for v in versions
        ],
    )


def receipts(db, key):
    yield from db.scalars(select(cases.c.envelope).order_by(cases.c.id))
    for row in db.execute(
        select(intake.issuance).order_by(intake.issuance.c.id)
    ).mappings():
        yield seal.sign({"schema": "tracecase-intake/1", **intake.brief(row)}, key)


def run(url, out, key, *, directory=None, bucket=None):
    """0 when everything that should move is in the package, 1 when a file could not be read."""
    out = Path(out)
    if out.exists():
        raise ValueError(f"{out} 已存在，請指定新的資料夾")
    db = opened(url)
    try:
        members = list(people(db, directory))
        units = {p["login"]: p["unit"] for p in members if p["active"]}
        (out / "files").mkdir(parents=True, mode=0o700)
        out.chmod(0o700)
        skipped = []

        def write(name, rows):
            count = 0
            with (out / name).open("w") as f:
                for count, row in enumerate(rows, 1):
                    f.write(json.dumps(row, ensure_ascii=False) + "\n")
            return count

        def documents():
            source = Source(bucket)
            for row in (
                db.execute(select(docs).order_by(docs.c.id)).mappings().all()
            ):
                found = document(db, source, row, units, out / "files")
                if isinstance(found, dict):
                    yield found
                else:
                    skipped.append(
                        dict(id=row.id, owner=row.owner, name=row.name, why=found)
                    )

        def history():
            for log, table in (
                ("documents", events),
                ("organization", organization.audit),
            ):
                for row in db.execute(select(table).order_by(table.c.id)).mappings():
                    yield dict(log=log, **row)

        labels = dict(db.execute(select(organization.departments)).tuples().all())
        for unit in {p["unit"] for p in members if p["unit"]}:
            labels.setdefault(unit, unit)
        counts = dict(
            people=write("people.jsonl", members),
            departments=write(
                "departments.jsonl",
                (dict(code=c, name=n) for c, n in sorted(labels.items())),
            ),
            documents=write("documents.jsonl", documents()),
            skipped=write("skipped.jsonl", skipped),
            events=write("events.jsonl", history()),
            receipts=write("receipts.jsonl", receipts(db, key)),
        )
        (out / "left.json").write_text(
            json.dumps(
                {
                    name: db.scalar(select(func.count()).select_from(table))
                    for name, table in LEFT.items()
                }
            )
        )
        (out / "signing.pub").write_bytes(key.public_key().public_bytes_raw())
        manifest = dict(
            schema=SCHEMA,
            at=datetime.now(timezone.utc).isoformat(timespec="seconds"),
            last_event=db.scalar(select(func.max(events.c.id))) or 0,
            counts=counts,
            files={
                p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                for p in sorted(out.iterdir())
                if p.is_file()
            },
        )
        # Written last, so a package without it was cut short.
        (out / "manifest.json").write_text(
            json.dumps(seal.sign(manifest, key), ensure_ascii=False)
        )
        return int(any(s["why"] == "unreadable" for s in skipped))
    except BaseException:
        shutil.rmtree(out, ignore_errors=True)
        raise
    finally:
        db.close()
        db.engine.dispose()


def main():
    parser = argparse.ArgumentParser(description="匯出舊平台的文件，交給新平台匯入")
    parser.add_argument("out", type=Path)
    parser.add_argument(
        "--key", type=Path, required=True, help="舊平台的 signing.key，用來簽署清單"
    )
    parser.add_argument("--directory", type=Path, help="企業目錄登入的帳號設定檔")
    args = parser.parse_args()
    if os.getenv("TRACECASE_READ_ONLY") != "1":
        print(
            "提醒：尚未設定 TRACECASE_READ_ONLY=1（唯讀），匯出後的新變更不會帶到新平台。",
            file=sys.stderr,
        )
    try:
        code = run(
            os.environ.get("TRACECASE_DATABASE_URL", "sqlite:///data/documents.sqlite3"),
            args.out,
            Ed25519PrivateKey.from_private_bytes(args.key.read_bytes()),
            directory=args.directory,
            bucket=Bucket(os.environ["TRACECASE_BUCKET"])
            if os.getenv("TRACECASE_BUCKET")
            else None,
        )
    except ValueError as problem:
        parser.error(str(problem))
    skipped = [json.loads(x) for x in (args.out / "skipped.jsonl").open()]
    reasons = dict(
        L5="L5 極機密，留在舊平台", held="資安隔離中，留在舊平台", unreadable="檔案讀不到或摘要不符"
    )
    for s in skipped:
        print(f"未匯出 {s['id']} {s['name']}（{s['owner']}）：{reasons[s['why']]}")
    print(f"已匯出到 {args.out}，未匯出 {len(skipped)} 份。")
    digest = hashlib.sha256((args.out / "manifest.json").read_bytes()).hexdigest()
    print(f"清單摘要（匯入時要輸入）：{digest}")
    sys.exit(code)


if __name__ == "__main__":
    main()
