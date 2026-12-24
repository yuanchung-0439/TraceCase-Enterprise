"""Container readiness and local account provisioning from a trusted terminal."""

import argparse
import os
import sys
from urllib.request import ProxyHandler, build_opener

from redis import Redis
from sqlalchemy import create_engine, text

from .passwords import ROLES, manage, operator_ledger, prompt
from .storage import Bucket

ACCOUNTS = {
    "FIN-17": ("文件擁有者", "employee"),
    "FIN-18": ("同部門員工", "employee"),
    "MGR-02": ("簽核主管", "manager"),
    "SOC-04": ("資安分析師", "analyst"),
    "AUD-01": ("稽核覆核人", "reviewer"),
}


def check():
    import json

    opener = build_opener(ProxyHandler({}))
    with opener.open("http://127.0.0.1:8093/api/config", timeout=10) as response:
        if not json.load(response).get("password"):
            raise RuntimeError("Expected password login")
    engine = create_engine(os.environ["TRACECASE_DATABASE_URL"])
    with engine.connect() as db:
        db.execute(text("SELECT 1"))
    engine.dispose()
    with Redis.from_url(os.environ["TRACECASE_REDIS"], socket_timeout=5) as client:
        if not client.ping():
            raise RuntimeError("Redis offline")
    Bucket(os.environ["TRACECASE_BUCKET"])
    if os.getenv("TRACECASE_PREVIEW_SOCKET"):
        from engine import office

        office.request()
        print("LibreOffice preview OK")
    if os.getenv("TRACECASE_GUARD_SOCKET"):
        check_protection()


def check_protection():
    import httpx
    from guard.ollama import endpoint
    from engine import dlp, fileguard

    fileguard.preflight()
    available = dlp.capabilities()
    if not all(
        available.get(k) is True for k in ("presidio", "zh", "deberta", "judge")
    ):
        raise RuntimeError("Incomplete document inspection service")
    with httpx.Client(timeout=10, trust_env=False) as client:
        response = client.get(endpoint("tags"))
        response.raise_for_status()
        names = {
            row["name"].removesuffix(":latest") for row in response.json()["models"]
        }
    for key in ("TRACECASE_WORKFLOW_MODEL", "TRACECASE_WORKFLOW_EMBEDDING"):
        if os.environ[key].removesuffix(":latest") not in names:
            raise RuntimeError("Ollama model unavailable")
    print("ClamAV / Presidio / zh / DeBERTa / Ollama OK")


def new_member(ledger):
    actor = input("新帳號（英數、底線、連字號） ").strip()
    unit = input("部門代碼（同部門請使用相同代碼） ").strip()
    role = input("角色  1 成員  2 主管  3 資安  4 稽核　").strip()
    if role not in ("1", "2", "3", "4") or not unit or not actor:
        raise ValueError("請指定帳號、部門及角色")
    manage(
        ledger,
        actor,
        password=prompt(),
        unit=unit,
        role=ROLES[int(role) - 1],
        create_only=True,
    )
    print(f"已建立 {actor}，部門 {unit}。")


def show_login():
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        raise RuntimeError("請使用互動式終端機")
    ledger = operator_ledger()
    print("首次使用請建立密碼，已有密碼可直接到瀏覽器登入。重設後所有舊登入失效。")
    for number, (actor, (label, _)) in enumerate(ACCOUNTS.items(), 1):
        print(f"  {number}   {actor}  {label}")
    print("  6   新增其他部門或自訂帳號")
    while True:
        answer = input("請選擇帳號或新增成員，按 Enter 離開。 ").strip()
        if not answer:
            return
        try:
            if answer == "6":
                new_member(ledger)
                continue
            if answer not in ("1", "2", "3", "4", "5"):
                continue
            actor = tuple(ACCOUNTS)[int(answer) - 1]
            manage(
                ledger,
                actor,
                password=prompt(),
                role=ACCOUNTS[actor][1],
                unit="finance",
            )
            print(f"已設定 {actor}，請用此帳號與新密碼登入。")
        except ValueError as e:
            print(e)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["check", "login"])
    action = parser.parse_args().action
    try:
        if action == "check":
            check()
            print("Gateway / PostgreSQL / Redis / MinIO OK")
        else:
            show_login()
    except (EOFError, KeyboardInterrupt):
        return
    except Exception as exc:
        raise SystemExit(
            f"TraceCase {action} failed ({type(exc).__name__}). See docs/deploy.md."
        ) from None


if __name__ == "__main__":
    main()
