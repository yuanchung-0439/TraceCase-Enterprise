"""Canonical signed envelopes and standalone verification against a trusted public key."""

import argparse
import base64
import json
import os
from pathlib import Path

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.ed25519 import (
    Ed25519PrivateKey,
    Ed25519PublicKey,
)


def canonical(data):
    return json.dumps(
        data, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False
    ).encode()


def signing_key(root):
    path = root / "signing.key"
    if not path.exists():
        with os.fdopen(
            os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb"
        ) as f:
            f.write(Ed25519PrivateKey.generate().private_bytes_raw())
    key = Ed25519PrivateKey.from_private_bytes(path.read_bytes())
    public = root / "signing.pub"
    raw = key.public_key().public_bytes_raw()
    if public.exists() and public.read_bytes() != raw:
        raise ValueError("簽章金鑰不符")
    public.write_bytes(raw)
    return key


def sign(payload, key):
    return {
        "payload": payload,
        "signature": base64.b64encode(key.sign(canonical(payload))).decode(),
    }


def verify(envelope, public):
    if set(envelope) != {"payload", "signature"}:
        raise ValueError("unexpected envelope")
    payload = envelope["payload"]
    public.verify(
        base64.b64decode(envelope["signature"], validate=True), canonical(payload)
    )
    return payload


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("report", type=Path)
    parser.add_argument("--public", type=Path, required=True)
    args = parser.parse_args()
    try:
        payload = verify(
            json.loads(args.report.read_bytes()),
            Ed25519PublicKey.from_public_bytes(args.public.read_bytes()),
        )
        if payload["schema"] == "tracecase-intake/1":
            print("收件簽章有效", payload["id"], payload["state"], payload["sha256"])
            return
        if payload["schema"] == "tracecase-workflow/1":
            if payload["state"] not in ("completed", "failed", "cancelled"):
                raise ValueError()
            print("簽章有效", payload["job"], payload["state"], payload["digest"])
            return
        if payload["state"] != "closed" or payload["schema"] != "tracecase/1":
            raise ValueError()
    except (InvalidSignature, ValueError, TypeError, KeyError):
        parser.error("報告未結案或簽章驗證失敗")
    print("簽章有效", payload["case"], payload["history"][-1]["at"])


if __name__ == "__main__":
    main()
