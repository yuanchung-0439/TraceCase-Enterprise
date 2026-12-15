"""Isolated enterprise acceptance with a real TLS issuer and local detectors."""

import base64
from contextlib import ExitStack, contextmanager
from datetime import datetime, timedelta, timezone
import fcntl
import ipaddress
import json
import os
from pathlib import Path
import secrets
import socketserver
import ssl
import struct
import subprocess
import sys
import tempfile
from threading import Thread
import time
from uuid import uuid4

import bcrypt
import httpx
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / "data/acceptance"
ORIGIN = "https://127.0.0.1:18443"
ISSUER = "https://127.0.0.1:18556"
CALLBACK = ORIGIN + "/api/sso/callback"
CLAM = "clamav/clamav@sha256:46eb6eaa5c37f92e472b9347090a5bb09f6d2ed57a0fce36af0843ddea98eddd"
MARKER = b"TRACECASE_ACCEPTANCE_FIXTURE_BLOCK"
ROLES = {
    "owner": "employee",
    "reader": "employee",
    "manager": "manager",
    "analyst": "analyst",
    "reviewer": "reviewer",
}


def require(condition, label):
    if not condition:
        raise RuntimeError(label)


def wait_for(label, check, timeout=120):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        try:
            if check():
                return
        except (httpx.HTTPError, ConnectionError, FileNotFoundError):
            pass
        time.sleep(0.5)
    raise RuntimeError(label + " 未就緒")


def certificate(folder):
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    name = x509.Name(
        [x509.NameAttribute(NameOID.COMMON_NAME, "TraceCase local acceptance")]
    )
    now = datetime.now(timezone.utc)
    cert = (
        x509.CertificateBuilder()
        .subject_name(name)
        .issuer_name(name)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - timedelta(minutes=1))
        .not_valid_after(now + timedelta(hours=8))
        .add_extension(
            x509.SubjectAlternativeName(
                [x509.IPAddress(ipaddress.ip_address("127.0.0.1"))]
            ),
            critical=False,
        )
        .sign(key, hashes.SHA256())
    )
    (folder / "key.pem").write_bytes(
        key.private_bytes(
            serialization.Encoding.PEM,
            serialization.PrivateFormat.PKCS8,
            serialization.NoEncryption(),
        )
    )
    (folder / "cert.pem").write_bytes(cert.public_bytes(serialization.Encoding.PEM))


def configure(folder, mode):
    certificate(folder)
    (folder / "fixture.ndb").write_text("TraceCaseFixture:0:*:" + MARKER.hex() + "\n")
    if mode == "password":
        return {
            name: dict(username=name, password=secrets.token_urlsafe(24))
            for name in ROLES
        }
    require(mode == "oidc", "驗收身分模式無效")
    dex = folder / "dex"
    dex.mkdir()
    certificate(dex)
    accounts = {}
    users = {}
    passwords = []
    for user, role in ROLES.items():
        uid = str(uuid4())
        sub = (
            base64.urlsafe_b64encode(b"\x0a\x24" + uid.encode() + b"\x12\x05local")
            .decode()
            .rstrip("=")
        )
        accounts[sub] = dict(
            id=user,
            role=role,
            unit="finance" if role in ("employee", "manager") else role,
        )
        email = user + "@tracecase.invalid"
        password = secrets.token_urlsafe(24)
        users[user] = dict(login=email, password=password)
        passwords.append(
            dict(
                email=email,
                hash=bcrypt.hashpw(password.encode(), bcrypt.gensalt()).decode(),
                username=user,
                userID=uid,
            )
        )
    cfg = dict(
        issuer=ISSUER,
        storage=dict(type="sqlite3", config={"file": ":memory:"}),
        web=dict(
            https="0.0.0.0:5556", tlsCert="/conf/cert.pem", tlsKey="/conf/key.pem"
        ),
        oauth2=dict(skipApprovalScreen=True),
        enablePasswordDB=True,
        staticPasswords=passwords,
        staticClients=[
            dict(id="tc-verify", public=True, redirectURIs=[CALLBACK], name="TraceCase")
        ],
    )
    (dex / "config.json").write_text(json.dumps(cfg))
    directory = dict(
        issuer=ISSUER,
        jwks=ISSUER + "/keys",
        audience="tc-api",
        oidc=dict(
            client_id="tc-verify",
            authorization_endpoint=ISSUER + "/auth",
            token_endpoint=ISSUER + "/token",
            redirect_uri=CALLBACK,
        ),
        accounts=accounts,
    )
    (folder / "directory.json").write_text(json.dumps(directory))
    return users


@contextmanager
def container(image, *args, command=(), env=None):
    cid = subprocess.check_output(
        ["docker", "run", "--rm", "-d", *args, image, *command], text=True, env=env
    ).strip()
    try:
        yield cid
    finally:
        subprocess.run(
            ["docker", "stop", "-t", "3", cid], stdout=subprocess.DEVNULL, check=False
        )


@contextmanager
def process(command, env, log):
    with (DATA / log).open("w") as stream:
        p = subprocess.Popen(
            command, cwd=ROOT, env=env, stdout=stream, stderr=subprocess.STDOUT
        )
        try:
            yield p
        finally:
            if p.poll() is None:
                p.terminate()
                try:
                    p.wait(10)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait()


class Scanner(socketserver.StreamRequestHandler):
    """Only accept bounded INSTREAM frames. No clamd control port is published."""

    def handle(self):
        self.request.settimeout(10)
        if self.rfile.read(10) != b"zINSTREAM\0":
            return
        body = bytearray()
        while True:
            header = self.rfile.read(4)
            if len(header) != 4:
                return
            length = struct.unpack("!I", header)[0]
            if not length:
                break
            if length > 65536 or length + len(body) > 5242880:
                return
            chunk = self.rfile.read(length)
            if len(chunk) != length:
                return
            body.extend(chunk)
        result = subprocess.run(
            [
                "docker",
                "exec",
                "-i",
                self.server.cid,
                "clamdscan",
                "--stream",
                "--no-summary",
                "-",
            ],
            input=body,
            capture_output=True,
            timeout=10,
        )
        if result.returncode == 0 and b": OK" in result.stdout:
            self.wfile.write(b"stream: OK\0")
        elif result.returncode == 1 and b" FOUND" in result.stdout:
            self.wfile.write(b"stream: detected FOUND\0")
        else:
            self.wfile.write(b"stream: ERROR\0")


@contextmanager
def scanner(path, cid):
    with socketserver.UnixStreamServer(str(path), Scanner) as server:
        server.cid = cid
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield
        finally:
            server.shutdown()
            thread.join()


def provision():
    from enterprise.passwords import operator_ledger, manage

    ledger = operator_ledger()
    for name, item in json.load(sys.stdin).items():
        role = ROLES[name]
        manage(
            ledger,
            name,
            role=role,
            unit="finance" if role in ("manager", "employee") else role,
            password=item["password"],
        )
    ledger.engine.dispose()


def gateway():
    import uvicorn
    from enterprise.server import make_app
    from enterprise.identity import Directory
    from enterprise.storage import Bucket
    from enterprise.seal import signing_key

    folder = Path(os.environ["TC_VERIFY_ROOT"])
    app = make_app(
        os.environ["TRACECASE_DATABASE_URL"],
        key=signing_key(folder),
        directory=Directory(folder / "directory.json")
        if os.getenv("TRACECASE_DIRECTORY")
        else None,
        bucket=Bucket(os.environ["TRACECASE_BUCKET"]),
        model=os.environ["TRACECASE_JUDGE"],
        embedding=os.environ["TC_EMBED"],
    )
    uvicorn.run(
        app,
        host="127.0.0.1",
        port=18443,
        ssl_keyfile=str(folder / "key.pem"),
        ssl_certfile=str(folder / "cert.pem"),
        proxy_headers=False,
        access_log=False,
    )


def local(path):
    p = Path(path).expanduser()
    return str(p if p.is_absolute() else ROOT / p)


def start(stack, folder, config, users, mode):
    env = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith(("TRACECASE_", "AWS_", "HF_", "PYTHONPATH"))
    }
    pg, redis, objects = [secrets.token_hex(24) for _ in range(3)]
    env.update(
        NO_PROXY="127.0.0.1,localhost",
        no_proxy="127.0.0.1,localhost",
        TRACECASE_MODE="production",
        TRACECASE_ORIGIN=ORIGIN,
        TC_VERIFY_ROOT=str(folder),
        TRACECASE_AUTH=mode,
        TRACECASE_BUCKET="acceptance",
        TRACECASE_S3_ENDPOINT="http://127.0.0.1:18900",
        AWS_ACCESS_KEY_ID="tracecase",
        AWS_SECRET_ACCESS_KEY=objects,
        AWS_DEFAULT_REGION="us-east-1",
        TRACECASE_DATABASE_URL=f"postgresql+psycopg://postgres:{pg}@127.0.0.1:18532/postgres",
        TRACECASE_REDIS=f"redis://:{redis}@127.0.0.1:18679/0",
        TRACECASE_CLAMD_SOCKET=str(folder / "av.sock"),
        TRACECASE_GUARD_SOCKET=str(folder / "guard.sock"),
        TRACECASE_JUDGE=config["judge"],
        TC_EMBED=config["embedding"],
        TESSDATA_PREFIX=local(config["tessdata"]),
        HF_HUB_OFFLINE="1",
    )
    require(
        subprocess.check_output(
            ["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"],
            text=True,
        ).startswith("unix://")
        and not env.get("DOCKER_HOST"),
        "只允許本機 Docker",
    )
    with httpx.Client(trust_env=False, timeout=5) as c:
        names = {
            x["name"] for x in c.get("http://127.0.0.1:11434/api/tags").json()["models"]
        }
        for name in (config["judge"], config["embedding"]):
            require(
                name in names or name + ":latest" in names, "缺少 Ollama 模型 " + name
            )
    guard_env = {
        k: v
        for k, v in env.items()
        if k
        in (
            "HOME",
            "LANG",
            "PATH",
            "TMPDIR",
            "HF_HUB_OFFLINE",
            "TRACECASE_JUDGE",
            "TRACECASE_GUARD_SOCKET",
        )
    }
    for key in ("zh", "deberta", "prompt_guard"):
        if config.get(key):
            guard_env["TRACECASE_" + key.upper()] = local(config[key])
    guard = stack.enter_context(
        process(
            [local(config["guard_python"]), "-m", "guard.service"],
            guard_env,
            "models.log",
        )
    )
    print("啟動本機模型與隔離服務", flush=True)

    def run(*a, **kw):
        return stack.enter_context(container(*a, **kw))

    av = run(
        CLAM,
        "--platform",
        "linux/amd64",
        "--network",
        "none",
        "--entrypoint",
        "/usr/sbin/clamd",
        "--mount",
        f"type=bind,source={folder}/fixture.ndb,target=/var/lib/clamav/local.ndb,readonly",
        command=["--foreground=true"],
    )
    run(
        "postgres:16",
        "-p",
        "127.0.0.1:18532:5432",
        "-e",
        "POSTGRES_PASSWORD",
        env=dict(env, POSTGRES_PASSWORD=pg),
    )
    run(
        "cgr.dev/chainguard/minio:latest",
        "-p",
        "127.0.0.1:18900:9000",
        "-e",
        "MINIO_ROOT_USER",
        "-e",
        "MINIO_ROOT_PASSWORD",
        command=["server", "/data"],
        env=dict(env, MINIO_ROOT_USER="tracecase", MINIO_ROOT_PASSWORD=objects),
    )
    (folder / "redis.conf").write_text("requirepass " + redis + '\nsave ""\n')
    run(
        "redis:7-alpine",
        "-p",
        "127.0.0.1:18679:6379",
        "--user",
        "0",
        "-v",
        f"{folder}/redis.conf:/test.conf:ro",
        command=["redis-server", "/test.conf"],
    )
    if mode == "oidc":
        env.update(
            TRACECASE_DIRECTORY=str(folder / "directory.json"),
            TRACECASE_IDP_CA=str(folder / "dex/cert.pem"),
        )
        run(
            "ghcr.io/dexidp/dex:v2.43.1",
            "--user",
            "0",
            "-p",
            "127.0.0.1:18556:5556",
            "-v",
            f"{folder}/dex:/conf:ro",
            command=["dex", "serve", "/conf/config.json"],
        )
    stack.enter_context(scanner(folder / "av.sock", av))

    def ready():
        require(guard.poll() is None, "檢測程序退出，請查 models.log")
        with httpx.Client(
            transport=httpx.HTTPTransport(uds=str(folder / "guard.sock")),
            trust_env=False,
        ) as client:
            return client.get("http://localhost/ready").status_code == 200

    wait_for("模型", ready)

    def scan_ready():
        result = subprocess.run(
            ["docker", "exec", "-i", av, "clamdscan", "--stream", "--no-summary", "-"],
            input=b"health",
            capture_output=True,
            timeout=12,
        )
        if result.returncode == 0:
            return True
        require(
            subprocess.run(
                ["docker", "inspect", av],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            ).returncode
            == 0,
            "ClamAV 結束",
        )
        return False

    wait_for("ClamAV", scan_ready)
    print(
        subprocess.check_output(
            ["docker", "exec", av, "clamscan", "-V"], text=True
        ).strip(),
        flush=True,
    )
    if mode == "password":
        subprocess.run(
            [sys.executable, "-m", "benchmarks.secure", "provision"],
            env=env,
            input=json.dumps(users),
            text=True,
            check=True,
        )
    for command in ("enterprise.bootstrap", "enterprise.deployment"):
        subprocess.run([sys.executable, "-m", command], env=env, check=True)
    app = stack.enter_context(
        process(
            [sys.executable, "-m", "benchmarks.secure", "gateway"], env, "gateway.log"
        )
    )
    tls = ssl.create_default_context(cafile=str(folder / "cert.pem"))

    def running():
        require(app.poll() is None, "閘道退出，請查 gateway.log")
        return (
            httpx.get(ORIGIN + "/api/config", verify=tls, trust_env=False).status_code
            == 200
        )

    wait_for("閘道", running, 35)
    for i in range(2):
        stack.enter_context(
            process([sys.executable, "-m", "enterprise.worker"], env, f"worker-{i}.log")
        )
    return tls


def run():
    cfg = json.loads((DATA / "local.json").read_text())
    with (
        tempfile.TemporaryDirectory(dir="/private/tmp", prefix="tc-verify-") as name,
        ExitStack() as stack,
    ):
        folder = Path(name)
        mode = "oidc" if sys.argv[1:] == ["--oidc"] else cfg.get("auth", "password")
        users = configure(folder, mode)
        tls = start(stack, folder, cfg, users, mode)
        print("HTTPS 閘道與模型已就緒", flush=True)
        from benchmarks.acceptance import verify

        report = verify(tls, users, folder, mode)
    return report


def main():
    os.umask(0o077)
    DATA.mkdir(mode=0o700, parents=True, exist_ok=True)
    with (DATA / "run.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            sys.exit("本機已有驗收程序執行中")
        output = DATA / ("oidc.json" if sys.argv[1:] == ["--oidc"] else "results.json")
        if output.name == "results.json" and output.exists():
            output.replace(DATA / "previous.json")
        report = run()
        temp = output.with_suffix(".tmp")
        temp.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n")
        temp.replace(output)
        print(
            f"通過 {len(report['checks'])} 項檢查，品質警示 {len(report['issues'])} 筆"
        )
        print(output)


if __name__ == "__main__":
    if sys.argv[1:] == ["provision"]:
        provision()
    elif sys.argv[1:] == ["gateway"]:
        gateway()
    else:
        main()
