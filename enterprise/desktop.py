"""Container-side readiness check and interactive local operator login."""

import argparse
import json
import os
import sys
from pathlib import Path
from urllib.request import ProxyHandler, Request, build_opener

from botocore.exceptions import BotoCoreError, ClientError

from .storage import Bucket

ACCOUNTS = {
    "FIN-17": "文件擁有者",
    "FIN-18": "同部門員工",
    "MGR-02": "簽核主管",
    "SOC-04": "資安分析師",
    "AUD-01": "稽核覆核人",
}


def check(keys):
    opener = build_opener(ProxyHandler({}))
    request = Request(
        "http://127.0.0.1:8093/api/health",
        headers={"Authorization": "Bearer " + keys["SOC-04"]},
    )
    with opener.open(request, timeout=10) as response:
        health = json.load(response)
    if health.get("ok") is not True or health.get("queue") != "redis":
        raise RuntimeError("PostgreSQL / Redis health check failed")
    Bucket(os.environ["TRACECASE_BUCKET"])  # HeadBucket with the gateway identity.


def show_login(keys):
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        raise RuntimeError("Open an interactive terminal to select a login.")
    print("\n請選擇要顯示的個人金鑰，只在自己的電腦操作。")
    for number, (actor, role) in enumerate(ACCOUNTS.items(), 1):
        print(f"  {number}   {actor}  {role}")
    while True:
        answer = input("輸入 1–5，直接按 Enter 離開，服務會繼續運行。 ").strip()
        if not answer:
            return
        if answer in ("1", "2", "3", "4", "5"):
            actor = tuple(ACCOUNTS)[int(answer) - 1]
            print(
                f"\n{actor}　只複製下一行到登入欄位，請勿分享或截圖。\n{keys[actor]}\n"
            )
        else:
            print("請輸入清單上的數字。")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["check", "login"])
    action = parser.parse_args().action
    try:
        keys = json.loads(Path("data/credentials.json").read_text())
        if not all(keys.get(actor) for actor in ACCOUNTS):
            raise RuntimeError("Missing local accounts")
        if action == "check":
            check(keys)
            print("Gateway / PostgreSQL / Redis / MinIO OK")
        else:
            show_login(keys)
    except (EOFError, KeyboardInterrupt):
        return
    except (
        KeyError,
        ValueError,
        RuntimeError,
        OSError,
        ClientError,
        BotoCoreError,
    ) as exc:
        raise SystemExit(
            f"TraceCase {action} failed ({type(exc).__name__}). See docs/deploy.md."
        ) from None


if __name__ == "__main__":
    main()
