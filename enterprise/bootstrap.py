"""Create the local Compose bucket once, leaving existing objects intact."""

import os
import time

import boto3
from botocore.exceptions import ClientError, EndpointConnectionError


def main():
    client = boto3.client("s3", endpoint_url=os.environ["TRACECASE_S3_ENDPOINT"])
    name = os.environ["TRACECASE_BUCKET"]
    from .storage import ZONES

    names = [name] + (
        [name + "-" + z.lower() for z in ZONES]
        if os.getenv("TRACECASE_ZONE_BUCKETS") == "1"
        else []
    )
    for _ in range(12):
        try:
            existing = {row["Name"] for row in client.list_buckets()["Buckets"]}
            for target in names:
                if target not in existing:
                    client.create_bucket(Bucket=target)
            return
        except (EndpointConnectionError, ClientError):
            time.sleep(2)
    raise RuntimeError("Object storage unavailable")


if __name__ == "__main__":
    main()
