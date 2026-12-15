"""Portable, signed backup of a repeatable-read database and its referenced objects."""

import argparse
from datetime import datetime, timezone, timedelta
import hashlib
import json
import os
from pathlib import Path
import tempfile
from uuid import uuid4

from cryptography.hazmat.primitives.asymmetric.ed25519 import (
    Ed25519PrivateKey,
    Ed25519PublicKey,
)
from sqlalchemy import create_engine, select, text, update

from . import catalog, policies, security, vault, intake, organization
from .backup import backup, restore
from .ledger import (
    workflows,
    runs,
    deliveries,
    bindings_flow,
    accounts,
    files,
    scans,
    meta,
)
from .storage import Bucket
from .seal import canonical, sign, verify


def copy_data(source, target, *, read=None, write=None):
    # Register all tables, including the API audit and policy modules.
    assert (
        organization.departments.metadata
        is catalog.audit.metadata
        is policies.delegates.metadata
        is security.holds.metadata
        is meta
    )
    meta.create_all(target)
    with source.connect() as src, target.begin() as dst:
        if src.dialect.name == "postgresql":
            src.exec_driver_sql(
                "SET TRANSACTION ISOLATION LEVEL REPEATABLE READ, READ ONLY"
            )
        else:
            src.exec_driver_sql("BEGIN")
        for table in meta.sorted_tables:
            if dst.scalar(select(1).select_from(table).limit(1)):
                raise ValueError("復原目標不是空庫")
        objects = {}
        for table in meta.sorted_tables:
            for raw in (
                src.execution_options(stream_results=True)
                .execute(select(table))
                .mappings()
            ):
                row = dict(raw)
                if table is scans and not (row["object_key"] or "").startswith(
                    "blocks:"
                ):
                    row["object_key"] = None
                if table is files or table is vault.blocks:
                    if table is files:
                        ref = row["doc"], row["version"]
                        scan = (
                            src.execute(
                                select(scans).where(
                                    scans.c.doc == ref[0], scans.c.version == ref[1]
                                )
                            )
                            .mappings()
                            .one()
                        )
                        pointer, zone = scan.object_key, scan.result["level"]
                        if (pointer or "").startswith("blocks:"):
                            if row["body"]:
                                raise ValueError("重複的版本內容")
                            dst.execute(table.insert().values(**row))
                            continue
                    else:
                        pointer, zone = row["pointer"], row["zone"]
                        row["pointer"] = None
                    if pointer:
                        if not read:
                            raise ValueError("缺少物件儲存連線")
                        row["body"] = read.read(pointer, row["size"])
                    if (
                        len(row["body"]) != row["size"]
                        or hashlib.sha256(row["body"]).hexdigest() != row["digest"]
                    ):
                        raise ValueError("文件摘要不符")
                    if write:
                        pointer = write.put(row["body"], zone)
                        if write.read(pointer, row["size"]) != row["body"]:
                            raise ValueError("復原物件驗證失敗")
                        if table is files:
                            objects[ref] = pointer
                        else:
                            row["pointer"] = pointer
                        row["body"] = b""
                dst.execute(table.insert().values(**row))
            if (
                dst.dialect.name == "postgresql"
                and table.autoincrement_column is not None
            ):
                name = table.name
                dst.execute(
                    text(
                        f"SELECT setval(pg_get_serial_sequence('{name}', 'id'), COALESCE(max(id),1), max(id) IS NOT NULL) FROM {name}"
                    )
                )
        for (doc, v), pointer in objects.items():
            result = dst.execute(
                update(scans)
                .where(scans.c.doc == doc, scans.c.version == v)
                .values(object_key=pointer)
            )
            if result.rowcount != 1:
                raise ValueError("缺少對應版本檢測")
    return len(objects)


def export(source, bucket, destination, key):
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "stage.db"
        stage = create_engine("sqlite:///" + str(path))
        try:
            copy_data(source, stage, read=bucket)
        finally:
            stage.dispose()
        return backup(path, destination, key)


def recover(source, engine, bucket, public):
    if bucket:
        for client, name in {(bucket.client, bucket.name), *bucket.routes.values()}:
            if client.list_objects_v2(Bucket=name, MaxKeys=1).get("KeyCount"):
                raise ValueError("目標儲存桶必須為空")
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "verified.db"
        restore(source, path, public)
        stage = create_engine("sqlite:///" + str(path))
        try:
            # Signed snapshots from the key-based desktop release lack this table.
            for table in (
                accounts,
                workflows,
                runs,
                deliveries,
                bindings_flow,
                vault.blocks,
                intake.rules,
                intake.notes,
                intake.issuance,
                organization.departments,
                organization.profiles,
                organization.audit,
                organization.reviews,
            ):
                table.create(stage, checkfirst=True)
            return copy_data(stage, engine, write=bucket)
        finally:
            stage.dispose()


def replicate(path, bucket, key, days):
    if not 1 <= days <= 3650:
        raise ValueError("保留天數無效")
    with tempfile.TemporaryDirectory() as tmp:
        restore(path, Path(tmp) / "check", key.public_key())
    prefix = "snapshots/" + uuid4().hex + "/"
    until = datetime.now(timezone.utc) + timedelta(days=days)
    lock = dict(
        ObjectLockMode="GOVERNANCE",
        ObjectLockRetainUntilDate=until,
        ChecksumAlgorithm="SHA256",
    )
    for name in ("snapshot.db", "manifest.json"):
        bucket.client.upload_file(
            str(path / name), bucket.name, prefix + name, ExtraArgs=lock
        )
    receipt = sign(
        {
            "prefix": prefix,
            "retain_until": until.isoformat(),
            "manifest_digest": hashlib.sha256(
                (path / "manifest.json").read_bytes()
            ).hexdigest(),
        },
        key,
    )
    bucket.client.put_object(
        Bucket=bucket.name,
        Key=prefix + "retention.json",
        Body=canonical(receipt),
        IfNoneMatch="*",
        **lock,
    )
    return prefix


def fetch(bucket, prefix, path, public):
    path.mkdir(mode=0o700, exist_ok=False)
    for name in ("retention.json", "manifest.json", "snapshot.db"):
        bucket.client.download_file(bucket.name, prefix + name, str(path / name))
    rule = verify(json.loads((path / "retention.json").read_text()), public)
    if (
        rule["prefix"] != prefix
        or rule["manifest_digest"]
        != hashlib.sha256((path / "manifest.json").read_bytes()).hexdigest()
    ):
        raise ValueError("快照識別碼不符")
    with tempfile.TemporaryDirectory() as tmp:
        restore(path, Path(tmp) / "check", public)
    return rule


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["export", "recover", "replicate", "fetch"])
    parser.add_argument("path", type=Path)
    parser.add_argument("--key", type=Path, required=True)
    parser.add_argument("--days", type=int, default=30)
    parser.add_argument("--prefix")
    args = parser.parse_args()
    private = args.command in ("export", "replicate")
    key = (
        Ed25519PrivateKey.from_private_bytes
        if private
        else Ed25519PublicKey.from_public_bytes
    )(args.key.read_bytes())
    bucket = Bucket(os.environ["TRACECASE_BUCKET"])
    if args.command == "replicate":
        print(replicate(args.path, bucket, key, args.days))
    elif args.command == "fetch":
        print(fetch(bucket, args.prefix, args.path, key))
    else:
        engine = create_engine(os.environ["TRACECASE_DATABASE_URL"])
        if args.command == "export":
            print(export(engine, bucket, args.path, key))
        else:
            print(recover(args.path, engine, bucket, key))


if __name__ == "__main__":
    main()
