"""Immutable-by-name objects. Never hand out a direct download URL."""

import os
from uuid import uuid4

import boto3
from botocore.config import Config


class Bucket:
    def __init__(self, name):
        self.name = name
        self.client = boto3.client(
            "s3",
            endpoint_url=os.environ.get("TRACECASE_S3_ENDPOINT"),
            config=Config(
                connect_timeout=3,
                read_timeout=10,
                retries={"max_attempts": 1},
                s3={"addressing_style": "path"},
            ),
        )
        self.client.head_bucket(Bucket=name)

    def put(self, body):
        key = "versions/" + uuid4().hex
        self.client.put_object(Bucket=self.name, Key=key, Body=body, IfNoneMatch="*")
        return key

    def read(self, key, size):
        stream = self.client.get_object(Bucket=self.name, Key=key)["Body"]
        try:
            return stream.read(size + 1)
        finally:
            stream.close()
