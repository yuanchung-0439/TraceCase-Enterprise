"""Deployment boundary shared by gateway, preflight and job workers."""

import os
from urllib.parse import urlsplit


def production():
    mode = os.getenv("TRACECASE_MODE", "local")
    if mode not in ("local", "production"):
        raise ValueError("TRACECASE_MODE 必須為 local 或 production")
    return mode == "production"


def origin():
    value = os.getenv("TRACECASE_ORIGIN", "")
    address = urlsplit(value)
    if (
        not address.hostname
        or address.username is not None
        or value != "https://" + address.netloc
    ):
        raise ValueError("正式模式需要唯一 HTTPS 來源，不含路徑")
    return value


def validate(demo=False, directory=None, url="", bucket=None, key=None, worker=False):
    if not production():
        return
    from .passwords import PasswordDirectory

    origin()
    if demo or not directory:
        raise ValueError("正式模式禁止演練")
    if isinstance(directory, PasswordDirectory):
        if os.getenv("TRACECASE_AUTH") != "password" or os.getenv(
            "TRACECASE_DIRECTORY"
        ):
            raise ValueError(
                "正式帳密模式需明確設定 TRACECASE_AUTH=password 並停用外部目錄"
            )
    else:
        if (
            os.getenv("TRACECASE_AUTH", "oidc") != "oidc"
            or not directory.browser
            or directory.browser.origin != origin()
        ):
            raise ValueError("正式單點登入需要企業目錄及相同來源的 OIDC")
        validate_roles(directory)
    if not url.startswith("postgresql+psycopg://") or not bucket or not (worker or key):
        raise ValueError("正式模式需要 PostgreSQL、物件儲存及持久簽章金鑰")
    for name in ("REDIS", "GUARD_SOCKET", "CLAMD_SOCKET"):
        if not os.getenv("TRACECASE_" + name):
            raise ValueError("未設定 TRACECASE_" + name)
    from engine.fileguard import preflight
    from engine.dlp import capabilities

    preflight()
    caps = capabilities()
    if not all(caps.get(k) for k in ("presidio", "zh", "judge")):
        raise ValueError("防護服務需要 Presidio、中文分類器與 Judge")


def validate_roles(directory):
    if production() and not {"analyst", "reviewer", "employee", "manager"} <= set(
        directory.roles.values()
    ):
        raise ValueError("企業目錄缺少必要角色")


def preflight():
    """Read-only checks against the configured enterprise dependencies."""
    from pathlib import Path
    from redis import Redis
    from sqlalchemy import create_engine, text
    from .identity import Directory
    from .storage import Bucket

    if not production():
        raise ValueError("先設定 TRACECASE_MODE=production")
    url = os.environ["TRACECASE_DATABASE_URL"]
    from .passwords import PasswordDirectory

    directory = (
        Directory(Path(os.environ["TRACECASE_DIRECTORY"]))
        if os.getenv("TRACECASE_DIRECTORY")
        else PasswordDirectory()
    )
    bucket = Bucket(os.environ["TRACECASE_BUCKET"])
    validate(directory=directory, url=url, bucket=bucket, worker=True)
    engine = create_engine(url, connect_args={"connect_timeout": 5})
    try:
        with engine.connect() as db:
            db.execute(text("SELECT 1"))
            if isinstance(directory, PasswordDirectory):
                from .ledger import accounts
                from sqlalchemy import select

                directory.roles.update(
                    dict(
                        db.execute(
                            select(accounts.c.name, accounts.c.role).where(
                                accounts.c.active
                            )
                        ).all()
                    )
                )
                validate_roles(directory)
    finally:
        engine.dispose()
    with Redis.from_url(
        os.environ["TRACECASE_REDIS"], socket_connect_timeout=5, socket_timeout=5
    ) as redis:
        if not redis.ping():
            raise ValueError("Redis 未就緒")
    if isinstance(directory, PasswordDirectory):
        print("PostgreSQL / Redis / S3 / JWT / OCR / ClamAV / Guard OK")
        return
    if not directory.keys.get_signing_keys():
        raise ValueError("找不到可用 JWKS")
    print("PostgreSQL / Redis / S3 / JWKS / OCR / ClamAV / Guard OK")


if __name__ == "__main__":
    try:
        preflight()
    except Exception as exc:
        raise SystemExit(
            "企業環境檢查未通過 (" + type(exc).__name__ + ")，請核對 docs/production.md"
        ) from None
