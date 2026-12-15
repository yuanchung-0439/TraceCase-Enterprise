"""Translate questions into editable filters. Facts always come from the signed rows."""

import json
import re

import httpx
from guard.ollama import endpoint

GROUPS = {
    "all": "全部事件",
    "approval": "簽核與申請",
    "delivery": "傳輸過程",
    "refused": "拒絕與失效",
    "complete": "完成回應",
}


def plan(question, model):
    intent = "all"
    for regex, group in [
        (r"拒|駁|失效|deny", "refused"),
        (r"完成|成功|送出|complete", "complete"),
        (r"簽|核|批准|申請|approve", "approval"),
        (r"傳輸|交付|下載|位元|transfer", "delivery"),
    ]:
        if re.search(regex, question, re.I):
            intent = group
            break
    result = {"group": intent, "mode": "rules"}
    if not model:
        return result
    schema = {
        "type": "object",
        "properties": {"group": {"type": "string", "enum": list(GROUPS)}},
        "required": ["group"],
        "additionalProperties": False,
    }
    try:
        with httpx.Client(trust_env=False, timeout=40) as client:
            response = client.post(
                endpoint("chat"),
                json={
                    "model": model,
                    "stream": False,
                    "format": schema,
                    "options": {"temperature": 0},
                    "messages": [
                        {
                            "role": "system",
                            "content": "依調查問題選一種事件類別。無法判斷選 all。只輸出 JSON。"
                            + json.dumps(GROUPS, ensure_ascii=False),
                        },
                        {"role": "user", "content": question},
                    ],
                },
            )
            response.raise_for_status()
            data = json.loads(response.json()["message"]["content"])
            if set(data) == {"group"} and data["group"] in GROUPS:
                return dict(group=data["group"], mode="model")
            result["mode"] = "rejected"
    except (httpx.HTTPError, ValueError, KeyError, TypeError):
        result["mode"] = "offline"
    return result


def execute(item, group, actor):
    def matches(e):
        kind = e["kind"]
        return {
            "all": True,
            "approval": kind.startswith(("approval.", "download.")),
            "delivery": kind.startswith("transfer."),
            "refused": kind
            in ("access.denied", "approval.denied", "approval.invalidated"),
            "complete": kind == "transfer.completed",
        }[group]

    rows = item["events"]
    selected = [e for e in rows if matches(e)]
    final = [e for e in selected if not actor or e["actor"] == actor]
    completed = [e for e in final if e["kind"] == "transfer.completed"]
    summary = f"符合 {len(final)} 筆事件"
    if completed:
        summary += f"，其中 {len(completed)} 次完成回應，共 {sum(e['bytes'] for e in completed)} bytes。無法證明收件端已儲存或外傳。"
    else:
        summary += "。目前篩選結果沒有完成回應的證據。"
    return dict(
        group=group,
        actor=actor,
        matched=[e["id"] for e in selected],
        citations=[e["id"] for e in final],
        summary=summary,
    )
