"""Chunked intake and storage. No object key is accepted from an HTTP caller."""

import hashlib
import tempfile
from uuid import uuid4

from botocore.exceptions import BotoCoreError, ClientError
from sqlalchemy import Column, Integer, String, Table, LargeBinary, select, delete
from .ledger import meta, Rejected

PART = 4 * 1024**2
INSPECTION_LIMIT = 8 * 1024**2
blocks = Table(
    "tc_vault_blocks",
    meta,
    Column("batch", String, primary_key=True),
    Column("part", Integer, primary_key=True),
    Column("zone", String, nullable=False),
    Column("size", Integer, nullable=False),
    Column("digest", String, nullable=False),
    Column("pointer", String),
    Column("body", LargeBinary, nullable=False),
)


def write(db, bucket, stream, zone, expected, *, created=None):
    key = "blocks:" + uuid4().hex
    stream.seek(0)
    digest = hashlib.sha256()
    part = 0
    while chunk := stream.read(PART):
        digest.update(chunk)
        pointer = bucket.put(chunk, zone) if bucket else None
        if pointer and created is not None:
            created.append(pointer)
        db.execute(
            blocks.insert().values(
                batch=key,
                part=part,
                zone=zone,
                size=len(chunk),
                digest=hashlib.sha256(chunk).hexdigest(),
                pointer=pointer,
                body=b"" if pointer else chunk,
            )
        )
        part += 1
    if not part or digest.hexdigest() != expected:
        raise Rejected("暫存檔摘要不符")
    return key


def open_verified(db, bucket, key, size, checksum):
    tmp = tempfile.TemporaryFile()
    try:
        digest = hashlib.sha256()
        for part in range((size + PART - 1) // PART):
            row = (
                db.execute(
                    select(blocks).where(blocks.c.batch == key, blocks.c.part == part)
                )
                .mappings()
                .first()
            )
            if not row or row.size > PART or (row.pointer and not bucket):
                raise Rejected("隔離儲存區不完整", 503)
            chunk = bucket.read(row.pointer, row.size) if row.pointer else row.body
            if (
                len(chunk) != row.size
                or hashlib.sha256(chunk).hexdigest() != row.digest
            ):
                raise Rejected("分段摘要不符")
            digest.update(chunk)
            tmp.write(chunk)
        if tmp.tell() != size or digest.hexdigest() != checksum:
            raise Rejected("文件摘要不符")
        tmp.seek(0)
        return tmp
    except (OSError, ClientError, BotoCoreError) as exc:
        tmp.close()
        raise Rejected("儲存區讀取失敗", 503) from exc
    except BaseException:
        tmp.close()
        raise


def discard(db, key):
    pointers = list(
        db.scalars(
            select(blocks.c.pointer).where(
                blocks.c.batch == key, blocks.c.pointer.is_not(None)
            )
        )
    )
    db.execute(delete(blocks).where(blocks.c.batch == key))
    return pointers
