"""Take one job at a time from the C# core. Knows nothing except the file it was handed."""

import ctypes
import hashlib
import logging
import os
import signal
import sys
import threading

import httpx

from . import office, preview, render, sandbox
from .assess import LIMIT, assess
from .errors import Unavailable
from .policy import Policy

BEAT = 30
PR_SET_DUMPABLE = 4
SIGNING = ("render", "seal", "verify", "verifypersonal", "extend")
log = logging.getLogger("engine")


class Checksum(Exception):
    pass


class LeaseLost(Exception):
    pass


class Download:
    """Hashes a file as it is read, so a 5 GB upload never has to fit in memory or on disk."""

    def __init__(self, chunks):
        self.chunks = chunks
        self.rest = b""
        self.hash = hashlib.sha256()

    def read(self, size=-1):
        parts = [self.rest]
        length = len(self.rest)
        while size < 0 or length < size:
            chunk = next(self.chunks, None)
            if chunk is None:
                break
            self.hash.update(chunk)
            parts.append(chunk)
            length += len(chunk)
        data = b"".join(parts)
        if size < 0:
            self.rest = b""
            return data
        self.rest = data[size:]
        return data[:size]

    def verify(self, expected):
        while self.read(1 << 20):
            pass
        if self.hash.hexdigest() != expected:
            raise Checksum()


class Verified(Download):
    """A file small enough to parse. Nothing reads it before its checksum matched."""

    def __init__(self, chunks, expected):
        super().__init__(chunks)
        self.rest = super().read()
        if self.hash.hexdigest() != expected:
            raise Checksum()


def take_token():
    """Files are parsed in child processes, and those must never be able to act as the engine."""
    token = os.environ.pop("TRACECASE_ENGINE_TOKEN")
    if sys.platform == "linux":
        # The kernel still shows what this process started with, so close /proc to the others too.
        libc = ctypes.CDLL(None, use_errno=True)
        if libc.prctl(PR_SET_DUMPABLE, 0, 0, 0, 0):
            raise OSError(ctypes.get_errno(), "prctl")
    return token


def connect(url, token, transport=None):
    return httpx.Client(
        base_url=url,
        headers={"Authorization": "Bearer " + token},
        timeout=60,
        trust_env=False,
        transport=transport,
    )


def call(client, method, path, lease, **options):
    response = client.request(method, path, headers={"X-Lease": lease}, **options)
    check(response)


def check(response):
    """The core or its storage being down says nothing about the file."""
    if response.status_code == 409:
        raise LeaseLost()
    if response.status_code >= 500:
        raise Unavailable("core")
    response.raise_for_status()


def inspect_job(client, job, policy):
    source = job["input"]
    headers = {"X-Lease": job["lease"]}
    with client.stream("GET", source["url"], headers=headers) as response:
        check(response)
        chunks = response.iter_bytes(1 << 20)
        if source["size"] <= LIMIT:
            file = Verified(chunks, source["sha256"])
        else:
            file = Download(chunks)
        result = assess(source["name"], file, source["size"], policy)
        if source["size"] > LIMIT and result["reason"] != "malware":
            file.verify(source["sha256"])
    return result


def preview_job(client, job, policy, path):
    source = job["input"]
    if source["size"] > LIMIT:
        return dict(pages=0, notice=preview.TOO_LONG)
    headers = {"X-Lease": job["lease"]}
    with client.stream("GET", source["url"], headers=headers) as response:
        check(response)
        body = Verified(response.iter_bytes(1 << 20), source["sha256"]).read()
    notices = []
    count = 0
    for page in preview.pages(
        source["name"], body, job["scan"], policy, notices.append
    ):
        count += 1
        call(client, "PUT", f"{path}/parts/{count}", job["lease"], json=page)
    return dict(pages=count, notice=notices[0] if notices else None)


def fetch(client, job, source):
    """One small file, checked before anything reads it. Only this job's own address on the core is allowed."""
    if not source["url"].startswith("/internal/jobs/" + job["id"] + "/"):
        raise ValueError("url")
    if source["size"] > render.MAX_BYTES + (8 << 20):  # A signed file is a little larger.
        raise ValueError("size")
    with client.stream(
        "GET", source["url"], headers={"X-Lease": job["lease"]}
    ) as response:
        check(response)
        return Verified(response.iter_bytes(1 << 20), source["sha256"]).read()


def signing_job(client, job, path):
    """Render, seal and verify. The result says what was found; the core decides what it means."""
    args, files = {}, {}
    if job["kind"] == "render":
        source = job["input"]
        ext = source["name"].rsplit(".", 1)[-1].lower()
        if ext not in office.PAGED:
            return render.failed("這種檔案無法轉成 PDF。請改用 Office 文件或 PDF。")
        if source["size"] > render.MAX_BYTES:
            return render.failed("檔案超過 40 MB，無法產生定稿。")
        body = fetch(client, job, source)
        if ext != "pdf":
            try:
                body = office.request(ext, body)
            except ValueError:
                office.check()
                return render.failed("這份文件無法轉成 PDF。")
        files["final"] = body
        if job["previous"]:
            files["previous"] = fetch(client, job, job["previous"])
    elif job["kind"] == "seal":
        args["stamp"] = job["stamp"]
        files["rendition"] = fetch(client, job, job["input"])
    else:
        args.update(roots=job["roots"], crls=job["crls"])
        files["signed"] = fetch(client, job, job["input"])
        if job["previous"]:
            files["previous"] = fetch(client, job, job["previous"])
    result, made = sandbox.run(job["kind"], args, files)
    for name, body in made.items():
        call(client, "PUT", f"{path}/output/{name}", job["lease"], content=body)
    return result


def run_one(client, kinds, wait=20):
    """False when nothing was ready."""
    response = client.post("/internal/jobs/claim", json=dict(kinds=kinds, wait=wait))
    response.raise_for_status()
    if response.status_code == 204:
        return False
    job = response.json()
    lease, path = job["lease"], "/internal/jobs/" + job["id"]
    finished = threading.Event()

    def beat():
        while not finished.wait(BEAT):
            try:
                call(client, "POST", path + "/beat", lease, json={})
            except LeaseLost:
                return
            except (httpx.HTTPError, Unavailable):
                log.warning("job %s: heartbeat failed", job["id"])

    beating = threading.Thread(target=beat, daemon=True)
    beating.start()
    # Messages name the job and the kind of failure only. File names and text stay out of logs.
    try:
        policy = Policy(**job["policy"])
        if job["kind"] == "preview":
            result = preview_job(client, job, policy, path)
        elif job["kind"] in SIGNING:
            result = signing_job(client, job, path)
        else:
            result = inspect_job(client, job, policy)
        report = "/done", dict(result=result)
        log.info("job %s: %s done", job["id"], job["kind"])
    except LeaseLost:
        log.warning("job %s: another worker took over", job["id"])
        return True
    except Unavailable as error:
        log.warning("job %s: %s is unavailable", job["id"], error)
        report = "/fail", dict(code="dependency_unavailable", retry=True)
    except httpx.TransportError as error:
        log.warning("job %s: core is unavailable: %s", job["id"], type(error).__name__)
        report = "/fail", dict(code="dependency_unavailable", retry=True)
    except Checksum:
        log.error("job %s: checksum mismatch", job["id"])
        report = "/fail", dict(code="checksum", retry=True)
    except Exception as error:
        log.error("job %s: %s", job["id"], type(error).__name__)
        report = "/fail", dict(code=type(error).__name__, retry=True)
    finally:
        finished.set()
        beating.join()
    try:
        call(client, "POST", path + report[0], lease, json=report[1])
    except LeaseLost:
        log.warning("job %s: another worker took over", job["id"])
    return True


def main():
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    logging.getLogger("httpx").setLevel(logging.WARNING)
    kinds = os.getenv("TRACECASE_ENGINE_KINDS", ",".join(("inspect", "preview", *SIGNING))).split(",")
    stopping = threading.Event()
    for name in (signal.SIGTERM, signal.SIGINT):
        signal.signal(name, lambda *_: stopping.set())
    with connect(os.environ["TRACECASE_API"], take_token()) as client:
        while not stopping.is_set():
            try:
                run_one(client, kinds)
            except (httpx.HTTPError, Unavailable) as error:
                log.warning("core is unavailable: %s", type(error).__name__)
                stopping.wait(3)


if __name__ == "__main__":
    main()
