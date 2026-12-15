"""Route immutable objects to administrator-defined storage zones."""

import json
import os
from pathlib import Path
from urllib.parse import urlsplit
from uuid import uuid4
import boto3
from botocore.config import Config

ZONES = ("Q", "L1", "L2", "L3", "L4", "L5")
CONFIG = Config(
    connect_timeout=3,
    read_timeout=15,
    retries={"max_attempts": 1},
    s3={"addressing_style": "path"},
)


def mapping():
    path = os.getenv("TRACECASE_VAULTS")
    if not path:
        if os.getenv("TRACECASE_MODE") == "production":
            raise ValueError("正式環境需要六個獨立儲存端點")
        return {}
    data = json.loads(Path(path).read_text())
    if set(data) != set(ZONES):
        raise ValueError("必須配置 Q 與 L1–L5")
    hosts = set()
    identities = set()
    for zone, r in data.items():
        url = urlsplit(r["endpoint"])
        if (
            url.scheme != "https"
            or not url.hostname
            or url.username
            or url.password
            or url.query
            or url.fragment
            or url.path not in ("", "/")
            or not r["bucket"]
        ):
            raise ValueError("儲存端點須使用 HTTPS")
        hosts.add(url.hostname.lower().rstrip("."))
        key = os.environ["TRACECASE_" + zone + "_ACCESS_KEY"]
        secret = os.environ["TRACECASE_" + zone + "_SECRET_KEY"]
        if not key or not secret:
            raise ValueError("儲存區憑證未設定")
        identities.add(key)
    if len(hosts) != 6 or len(identities) != 6:
        raise ValueError("各儲存區必須使用獨立主機及帳號")
    return data


class Bucket:
    def __init__(self, name):
        self.name = name
        self.client = boto3.client(
            "s3", endpoint_url=os.environ.get("TRACECASE_S3_ENDPOINT"), config=CONFIG
        )
        self.client.head_bucket(Bucket=name)
        self.routes = {}
        routes = mapping() if name == os.getenv("TRACECASE_BUCKET") else {}
        for zone in ZONES:
            if routes:
                r = routes[zone]
                client = boto3.client(
                    "s3",
                    endpoint_url=r["endpoint"],
                    aws_access_key_id=os.environ["TRACECASE_" + zone + "_ACCESS_KEY"],
                    aws_secret_access_key=os.environ[
                        "TRACECASE_" + zone + "_SECRET_KEY"
                    ],
                    config=CONFIG,
                )
                target = r["bucket"]
            elif os.getenv("TRACECASE_ZONE_BUCKETS") == "1" and name == os.getenv(
                "TRACECASE_BUCKET"
            ):
                client, target = self.client, name + "-" + zone.lower()
            else:
                client, target = self.client, name
            if target != name or routes:
                client.head_bucket(Bucket=target)
            self.routes[zone] = client, target
        self.separate = bool(routes)

    def locate(self, key):
        zone, _, _ = key.partition("/")
        if zone == "versions":
            if self.separate:
                raise OSError("舊版物件未完成分區遷移")
            return self.client, self.name
        if zone not in self.routes:
            raise OSError("未知儲存區")
        return self.routes[zone]

    def put(self, body, zone):
        key = zone + "/" + uuid4().hex
        client, name = self.locate(key)
        client.put_object(Bucket=name, Key=key, Body=body, IfNoneMatch="*")
        return key

    def read(self, key, size):
        client, name = self.locate(key)
        stream = client.get_object(Bucket=name, Key=key)["Body"]
        try:
            return stream.read(size + 1)
        finally:
            stream.close()

    def remove(self, key):
        client, name = self.locate(key)
        client.delete_object(Bucket=name, Key=key)
