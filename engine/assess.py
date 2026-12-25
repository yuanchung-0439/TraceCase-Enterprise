"""Decide what a file contains. The C# core decides what that means for access."""

from . import dlp, fileguard, office
from .errors import Rejected, Unavailable
from .inspection import inspect
from .media import MEDIA
from .screen import SECRETS, instruction, normalize

LIMIT = 8 * 1024**2
# Below MaxFileSize of clamd in deploy/compose.yaml. A person looks at every file over LIMIT, and is told.
SCANNED = 500 * 1024**2
RESTRICTED = {"疑似提示指令", "企業機密詞"}


def readable(name, size):
    ext = name.rsplit(".", 1)[-1].lower()
    known = MEDIA | fileguard.TEXT | (office.PAGED - office.LEGACY)
    return size <= LIMIT and (
        ext in known or ext in office.LEGACY and office.configured()
    )


def assess(name, file, size, policy):
    result = dict(
        verdict="ok",
        level="L2",
        fields={},
        method="",
        antivirus="off",
        displayOnly=False,
        displayDigest=None,
        reason=None,
    )

    def blocked(reason):
        return result | dict(verdict="blocked", level="L5", reason=reason)

    def opaque(method):
        return result | dict(verdict="opaque", level="L4", method=method)

    body = file.read() if readable(name, size) else None
    try:
        result["antivirus"] = (
            fileguard.antivirus(file if body is None else body, large=size > LIMIT)
            if size <= SCANNED
            else "large"
        )
    except OSError:
        raise Unavailable("antivirus") from None
    if result["antivirus"] == "infected":
        return blocked("malware")
    title = normalize(name)
    if dlp.sensitive(title):
        return blocked("secret")
    if instruction(title) or any(term in title.lower() for term in policy.terms):
        return blocked("restricted")
    if body is None:
        return opaque("超出自動檢測範圍")

    try:
        found = inspect(name, body, policy=policy, allow_manual=True)
    except Rejected as error:
        if error.status == 503:
            raise Unavailable("detectors") from None
        return opaque("文字超出檢測範圍")
    if found["level"] == "未判定":
        if found.get("mismatch"):
            return blocked("unreadable")
        if name.rsplit(".", 1)[-1].lower() in office.LEGACY:
            office.check()
        return opaque("無法自動解析")
    result.update(
        level=found["level"],
        fields=found["fields"],
        method=found["method"],
        displayOnly=bool(found.get("displayOnly")),
        displayDigest=found.get("displayDigest"),
    )
    if SECRETS & found["fields"].keys():
        return blocked("secret")
    if RESTRICTED & found["fields"].keys():
        return blocked("restricted")
    if found.get("opaque"):
        return opaque(found["method"])
    return result
