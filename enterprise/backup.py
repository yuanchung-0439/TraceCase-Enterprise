"""Online SQLite snapshot and offline restore to a new file. Keys stay outside the backup."""

import argparse
import hashlib
import json
import os
import shutil
import sqlite3
import tempfile
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path

from cryptography.hazmat.primitives.asymmetric.ed25519 import (
    Ed25519PrivateKey,
    Ed25519PublicKey,
)

from .seal import sign, verify


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check(path, public):
    with closing(
        sqlite3.connect(path.resolve().as_uri() + "?mode=ro&immutable=1", uri=True)
    ) as db:
        if db.execute("pragma integrity_check").fetchone() != ("ok",):
            raise ValueError("資料庫檢查失敗")
        if db.execute(
            "select 1 from tc_inspections where object_key is not null and object_key not like 'blocks:%' limit 1"
        ).fetchone():
            raise ValueError("外部物件須另行備份，拒絕產生不完整快照")

        def verify_blocks(batch, size, checksum, *, quarantine):
            h = hashlib.sha256()
            count = 0
            for i, (part, chunk, length, sha, pointer, zone) in enumerate(
                db.execute(
                    "select part,body,size,digest,pointer,zone from tc_vault_blocks where batch=? order by part",
                    (batch,),
                )
            ):
                if (
                    i != part
                    or pointer
                    or length != len(chunk)
                    or hashlib.sha256(chunk).hexdigest() != sha
                    or (zone == "Q") != quarantine
                ):
                    raise ValueError("分段內容不符")
                count += length
                h.update(chunk)
            if not count or count != size or h.hexdigest() != checksum:
                raise ValueError("分段版本摘要不符")

        versions = 0
        for body, checksum, size, pointer in db.execute(
            "select body,digest,size,object_key from tc_versions left join tc_inspections using(doc,version)"
        ):
            if pointer:
                verify_blocks(pointer, size, checksum, quarantine=False)
            elif len(body) != size or hashlib.sha256(body).hexdigest() != checksum:
                raise ValueError("版本內容不符")
            versions += 1
        if db.execute("select 1 from sqlite_master where name='tc_intakes'").fetchone():
            for batch, size, checksum in db.execute(
                "select source,size,digest from tc_intakes where state='pending'"
            ):
                verify_blocks(batch, size, checksum, quarantine=True)
        for number, case in db.execute("select id,envelope from tc_reviews"):
            if verify(json.loads(case), public)["case"] != number:
                raise ValueError("案件簽章不符")
        return versions


def backup(source, destination, key):
    destination.mkdir(mode=0o700, exist_ok=False)
    path = destination / "snapshot.db"
    with (
        closing(
            sqlite3.connect(source.resolve().as_uri() + "?mode=ro", uri=True)
        ) as live,
        closing(sqlite3.connect(path)) as snapshot,
    ):
        live.backup(snapshot, pages=256)
        snapshot.execute("pragma journal_mode=delete")
    count = check(path, key.public_key())
    metadata = dict(
        schema="tracecase-snapshot/1",
        versions=count,
        sha256=digest(path),
        at=datetime.now(timezone.utc).isoformat(),
    )
    (destination / "manifest.json").write_text(
        json.dumps(sign(metadata, key), indent=2) + "\n"
    )
    return metadata


def restore(source, destination, public):
    manifest = verify(json.loads((source / "manifest.json").read_text()), public)
    if manifest["schema"] != "tracecase-snapshot/1":
        raise ValueError("不支援的快照格式")
    if any(
        Path(str(destination) + suffix).exists()
        for suffix in ("", "-wal", "-shm", "-journal")
    ):
        raise FileExistsError(destination)
    with tempfile.TemporaryDirectory(dir=destination.parent) as tmp:
        path = Path(tmp) / "restore.db"
        shutil.copyfile(source / "snapshot.db", path)
        path.chmod(0o600)
        if (
            digest(path) != manifest["sha256"]
            or check(path, public) != manifest["versions"]
        ):
            raise ValueError("快照驗證失敗")
        # A restored copy must not replay outstanding approvals or scheduled writes.
        with closing(sqlite3.connect(path)) as db, db:
            at = datetime.now(timezone.utc)
            for key, doc, v, status in db.execute(
                "select id,doc,version,status from tc_requests where status in ('pending','approved','streaming')"
            ).fetchall():
                state, kind = (
                    ("unknown", "transfer.unknown")
                    if status == "streaming"
                    else ("invalidated", "approval.invalidated")
                )
                db.execute("update tc_requests set status=? where id=?", (state, key))
                db.execute(
                    "insert into tc_events (at,actor,kind,doc,version,ticket,reason) values (?,'system',?,?,?,?, 'restore')",
                    (at.isoformat(), kind, doc, v, key),
                )
            db.execute(
                "insert into tc_events (at,actor,kind,doc,version,reason) select ?,'system','edit.cancelled',doc,version,'restore' from tc_edits where state in ('queued','running','review')",
                (at.isoformat(),),
            )
            db.execute(
                "update tc_edits set state='cancelled', params='{}', finished=?,result='restore' where state in ('queued','running','review')",
                (int(at.timestamp()),),
            )
            db.execute("delete from tc_grants")
            if db.execute(
                "select 1 from sqlite_master where name='tc_intakes'"
            ).fetchone():
                for key, trail in db.execute(
                    "select id,trail from tc_intakes where state='pending'"
                ).fetchall():
                    cancelled = json.loads(trail) + [
                        dict(
                            actor="system",
                            role="gateway",
                            action="cancel",
                            reason="restore",
                            at=at.isoformat(),
                        )
                    ]
                    db.execute(
                        "update tc_intakes set state='cancelled',source=null,trail=? where id=?",
                        (json.dumps(cancelled), key),
                    )
                db.execute("delete from tc_vault_blocks where zone='Q'")
            if db.execute(
                "select 1 from sqlite_master where name='tc_workflow_delivery'"
            ).fetchone():
                db.execute(
                    "update tc_workflow_delivery set state='cancelled' where state='pending'"
                )
            if db.execute(
                "select 1 from sqlite_master where name='tc_workflow_triggers'"
            ).fetchone():
                db.execute("delete from tc_workflow_triggers")
            if db.execute(
                "select 1 from sqlite_master where name='tc_delegations'"
            ).fetchone():
                db.execute("delete from tc_delegations")
        os.link(path, destination)
    return manifest


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("operation", choices=["backup", "restore"])
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--key", type=Path, required=True)
    args = parser.parse_args()
    if args.operation == "backup":
        result = backup(
            args.source,
            args.destination,
            Ed25519PrivateKey.from_private_bytes(args.key.read_bytes()),
        )
    else:
        result = restore(
            args.source,
            args.destination,
            Ed25519PublicKey.from_public_bytes(args.key.read_bytes()),
        )
    print(json.dumps(result))


if __name__ == "__main__":
    main()
