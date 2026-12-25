"""Text findings are category counts and masked text. Never persist matched strings."""

from collections import Counter
from functools import lru_cache
import math
import os
import re
import ahocorasick
import httpx
from detect_secrets.plugins.aws import AWSKeyDetector
from detect_secrets.plugins.github_token import GitHubTokenDetector
from detect_secrets.plugins.jwt import JwtTokenDetector
from pydantic import BaseModel, FiniteFloat, StrictBool, StrictInt
from guard.fusion import decision
from .errors import Rejected
from .screen import normalize, instruction, secret, redact

EXTRA = {
    "健保卡號": r"健保(?:卡)?(?:號碼?)?[: ]{0,4}[0-9]{12}(?!\d)",
    "病歷號": r"(?<![A-Z0-9])MR[0-9]{8}(?!\d)",
    "信用卡": r"(?<![0-9])[0-9](?:[ -]?[0-9]){12,18}(?![0-9])",
    "統一編號": r"(?:統一編號|統編)[: ]{0,4}[0-9]{8}(?!\d)",
    "台灣地址": r"(?:地址[: ]?|[臺台北新桃竹中嘉南高基宜苗彰投雲屏花東澎金連][\u4e00-\u9fff]{1,2}[縣市])[\u4e00-\u9fff0-9]{1,30}(?:路|街|巷|大道)[\u4e00-\u9fff0-9-]{1,16}號",
}
# Every letterhead shows these, so they alone are L3. The detection service has its own names for them.
LETTERHEAD = {"統一編號", "台灣地址", "TW_UBN", "TW_ADDRESS", "TW_PHONE", "TW_MOBILE"}
# More different addresses than this are rather a list of customers or staff.
ADDRESSES = 5
CONTEXT = re.compile(
    r"(?:secret|token|密鑰|密碼|金鑰|憑證|password)[ :=]{1,8}([a-zA-Z0-9/+_=-]{20,256})",
    re.I,
)
PLUGINS = (AWSKeyDetector(), GitHubTokenDetector(), JwtTokenDetector())


class Verdict(BaseModel, extra="forbid"):
    spans: list[tuple[StrictInt, StrictInt, str]]
    scores: dict[str, FiniteFloat]
    block: StrictBool
    reviewed: StrictBool


def service(path, payload=None):
    try:
        transport = httpx.HTTPTransport(uds=os.environ["TRACECASE_GUARD_SOCKET"])
        with httpx.Client(
            transport=transport,
            timeout=65,
            trust_env=False,
            base_url="http://localhost",
        ) as client:
            r = client.post(path, json=payload) if payload else client.get(path)
            r.raise_for_status()
            return r.json()
    except (httpx.HTTPError, ValueError, OSError, KeyError):
        raise Rejected("本機安全檢測服務無法使用", 503) from None


@lru_cache(maxsize=16)
def keywords(terms):
    matcher = ahocorasick.Automaton()
    for term in terms:
        matcher.add_word(term, len(term))
    matcher.make_automaton()
    return matcher


def sensitive(text):
    if secret(text) or re.search(
        r"(?:postgres(?:ql)?|mysql|redis|mongodb)://[^/\s:@]{1,80}:[^/\s@]{1,256}@",
        text,
        re.I,
    ):
        return True
    if any(next(p.analyze_string(text), None) for p in PLUGINS):
        return True
    for value in CONTEXT.findall(text):
        entropy = -sum(
            (n / len(value)) * math.log2(n / len(value))
            for n in Counter(value).values()
        )
        if entropy >= 3.8:
            return True
    return False


def valid(kind, match):
    digits = [int(c) for c in match if c.isdigit()]
    if kind == "信用卡":
        return (
            len(set(digits)) > 1
            and sum(
                sum(divmod(d * (1 + i % 2), 10)) for i, d in enumerate(reversed(digits))
            )
            % 10
            == 0
        )
    if kind == "統一編號":
        total = sum(
            sum(divmod(d * w, 10)) for d, w in zip(digits, (1, 2, 1, 2, 1, 2, 4, 1))
        )
        return total % 5 == 0 or (digits[6] == 7 and (total + 1) % 5 == 0)
    return True


def analyze(raw, policy, *, use_service=True):
    text = normalize(raw)
    findings = Counter()
    if sensitive(text):
        return "", {"憑證格式": 1}, {}
    if instruction(text):
        findings["疑似提示指令"] = 1
    if policy.terms and next(keywords(tuple(policy.terms)).iter(text.lower()), None):
        findings["企業機密詞"] = 1
    masked = list(text)
    addresses = {
        m[0].removeprefix("地址").lstrip(": ")
        for m in re.finditer(EXTRA["台灣地址"], text)
    }
    if len(addresses) > ADDRESSES:
        findings["地址清單"] = 1
    for kind, pattern in EXTRA.items():
        for m in re.finditer(pattern, text, re.I):
            if valid(kind, m[0]):
                findings[kind] += 1
                masked[m.start() : m.end()] = ["•"] * len(m[0])
    details = {}
    if (
        text
        and use_service
        and os.getenv("TRACECASE_GUARD_SOCKET")
        and not findings.keys() & {"疑似提示指令", "企業機密詞"}
    ):
        if len(text) > 48000:
            raise Rejected("深度檢測文字上限為 48,000 字", 422)
        try:
            report = Verdict.model_validate(
                service(
                    "/scan",
                    dict(
                        text=text,
                        masked=redact("".join(masked)),
                        threshold=policy.threshold,
                    ),
                )
            )
            for a, b, kind in report.spans:
                if not (0 <= a < b <= len(text) and re.fullmatch("[A-Z_]{2,40}", kind)):
                    raise ValueError()
                masked[a:b] = ["•"] * (b - a)
                findings[kind] += 1
            if any(
                k not in ("zh", "deberta", "prompt_guard") or not 0 <= v <= 1
                for k, v in report.scores.items()
            ):
                raise ValueError()
            if (
                os.getenv("TRACECASE_MODE") == "production"
                and "zh" not in report.scores
            ):
                raise ValueError()
            forced, review = decision(report.scores, policy.threshold)
            if review and not report.reviewed:
                raise ValueError()
            if forced or report.block:
                findings["疑似提示指令"] = 1
            details = dict(scores=report.scores, reviewed=report.reviewed)
        except (ValueError, TypeError):
            raise Rejected("安全檢測結果格式異常", 503) from None
    return redact("".join(masked)), dict(findings), details
