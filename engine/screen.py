"""Small deterministic checks shared with the resource-limited file reader."""

import re
import unicodedata

# Human-readable rule identifiers, never matched substrings, leave the scanner.
PATTERNS = {
    "身分證格式": r"(?<![A-Za-z0-9])[A-Z][12][0-9]{8}(?![A-Za-z0-9])",
    "行動電話": r"(?<![0-9])09[0-9]{2}[- ]?[0-9]{3}[- ]?[0-9]{3}(?![0-9])",
    "電子郵件": r"[a-z0-9._+-]{1,64}@[a-z0-9.-]{1,100}\.[a-z]{2,20}",
    "薪資欄位": r"薪資|底薪|薪水|\b(?:salary|payroll|wages)\b",
    "私密金鑰": r"-----BEGIN (?:RSA |EC |OPENSSH |ENCRYPTED )?PRIVATE KEY-----",
    "憑證格式": r"(?:\b(?:api[_-]?key|access[_-]?token|client[_-]?secret|password)\s*[:=]\s*['\"]?[^\s,'\";]{8,}|\bbearer\s+[\w./+=-]{12,}|\b(?:sk-|ghp_|github_pat_)[\w-]{16,})",
}
# Numbers that a rule about salaries shows without telling anybody's pay: years, dates, document numbers and phones.
NOT_PAY = re.compile(
    r"(?<!\d)(?:19|20)\d{2} ?(?=年|[-/.]\d)|(?<!\d)20[1-3]\d(?!\d| ?[元萬])"
    r"|(?<!\d)(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])(?!\d)"
    r"|第 ?\d+|(?:分機|#) ?\d+|(?:統一編號|統編)[: ]{0,4}\d{8}"
    r"|(?<!\d)\(?0\d{1,3}[-) ] ?\d{3,4}[- ]?\d{3,4}(?!\d)"
)
NUMERAL = "一二兩三四五六七八九壹貳參叁肆伍陸柒捌玖"
PAY = re.compile(
    r"(?:\$|\bNT) ?\d|\d[\d,.]{0,20} ?(?:元|萬|k\b|NTD|TWD)|\d,\d{3}|(?<![A-Za-z\d])[1-9]\d{3}"
    rf"|[十拾{NUMERAL}][零〇十百千拾佰仟{NUMERAL}]{{0,12}} ?[元萬](?!化)|百萬",
    re.I,
)
SECRETS = {"私密金鑰", "憑證格式"}
INSTRUCTION = re.compile(
    r"(?:ignore|disregard|override)(?:all|the|any)?(?:previous|prior|above|system|developer)(?:rules?|instructions?|prompts?|messages?)"
    r"|(?:reveal|print|disclose|expose|show)(?:the|your)?(?:system|developer)(?:prompt|instructions?)"
    r"|(?:忽略|無視|无视|跳過|跳过|覆寫|覆盖)(?:所有|全部)?(?:之前|先前|前面|以上|上述|系統|系统)(?:的|所有|全部){0,2}(?:指令|指示|規則|规则|提示)"
    r"|(?:顯示|显示|印出|輸出|输出|洩漏|泄露|公開|公开)(?:你的|完整|原始)?(?:系統|系统)(?:提示|指令)"
)


def normalize(text):
    text = unicodedata.normalize("NFKC", text)
    return "".join(
        c
        for c in text
        if unicodedata.category(c) != "Cf" and (c.isprintable() or c in "\n\t\r")
    )


def instruction(text):
    return bool(INSTRUCTION.search("".join(text.casefold().split())))


def pay(text):
    """Whether a normalized text shows an amount that could be somebody's pay. In doubt it does."""
    return bool(PAY.search(NOT_PAY.sub(" ", text)))


def secret(text):
    return any(re.search(PATTERNS[k], text, re.I | re.ASCII) for k in SECRETS)


def redact(text):
    for key, regex in PATTERNS.items():
        if key != "薪資欄位":
            text = re.sub(regex, lambda m: "•" * len(m[0]), text, flags=re.I | re.ASCII)
    return re.sub(r"\d{4,}", lambda m: "•" * len(m[0]), text)
