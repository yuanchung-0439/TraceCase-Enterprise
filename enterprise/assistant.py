"""Ollama selects a review task. All historical claims are rendered from the ledger."""

import json

import httpx
from guard.ollama import endpoint

TASKS = {
    "endpoint": "核對受管端點是否收到相同版本。主機端回應不證明端點已儲存或對外投遞。",
    "scope": "核對申請版本、簽核人與有效期限，確認是否需要重新申請。",
    "reconcile": "核對閘道與傳輸紀錄。缺少結尾時維持未知，不能推論完整交付。",
}


QUESTIONS = {
    "endpoint": [
        "受管端點有相同版本的簽收紀錄嗎？",
        "端點留存的文件雜湊與核准版本一致嗎？",
    ],
    "scope": ["核准的版本與申請內容一致嗎？", "申請人是否仍在授權範圍內？"],
    "reconcile": [
        "閘道重啟前有傳輸結尾紀錄嗎？",
        "能從反向代理核對傳輸時間及位元組數嗎？",
    ],
}


def suggest(rows, model):
    # Refusal to replay a consumed approval must not hide a prior completed delivery.
    history = [
        e for e in rows if e["kind"] != "access.denied" and e["ticket"] is not None
    ]
    last = history[-1]
    outcome = last["kind"]
    expected = {
        "transfer.completed": "endpoint",
        "transfer.started": "reconcile",
        "transfer.unknown": "reconcile",
        "transfer.interrupted": "reconcile",
    }.get(outcome, "scope")
    result = {
        "mode": "rules",
        "outcome": outcome,
        "citations": [last["id"]],
        "task": TASKS[expected],
    }
    if not model:
        return result
    schema = {
        "type": "object",
        "properties": {
            "task": {"type": "string", "enum": list(TASKS)},
            "question": {"type": "string", "enum": QUESTIONS[expected]},
            "event": {"type": "integer", "enum": [e["id"] for e in history]},
        },
        "required": ["task", "event", "question"],
        "additionalProperties": False,
    }
    prompt = (
        "你是文件交付調查員，輸入按時間由舊到新排列。只看最後一筆的完整類型，event 填該筆數字 ID。"
        "分類規則：transfer.completed 對應 endpoint；transfer.started、transfer.interrupted、transfer.unknown 對應 reconcile；其他對應 scope。"
        "question 用繁體中文提出一個要向覆核者確認的具體問題，以問號結尾，限 60 字。勿陳述結論。"
        "endpoint 詢問端點簽收，scope 詢問核准範圍，reconcile 詢問缺漏紀錄。傳輸完成不代表外流。"
        "輸出 JSON。下列每筆為 [event, type]："
    )
    payload = {
        "model": model,
        "stream": False,
        "format": schema,
        "options": {"temperature": 0},
        "messages": [
            {
                "role": "user",
                "content": prompt + json.dumps([[r["id"], r["kind"]] for r in history]),
            }
        ],
    }
    try:
        with httpx.Client(trust_env=False, timeout=40) as client:
            response = client.post(endpoint("chat"), json=payload)
            response.raise_for_status()
            draft = json.loads(response.json()["message"]["content"])
        if (
            isinstance(draft, dict)
            and set(draft) == {"event", "task", "question"}
            and draft["event"] == last["id"]
            and draft["task"] == expected
            and isinstance(draft["question"], str)
            and 2 <= len(draft["question"]) <= 120
            and draft["question"].endswith(("？", "?"))
            and type(draft["event"]) is int
        ):
            result["mode"] = "verified"
            result["model"] = model
            result["question"] = (
                draft["question"]
                if draft["question"] in QUESTIONS[expected]
                else QUESTIONS[expected][0]
            )
        else:
            result["mode"] = "rejected"
    except (httpx.HTTPError, ValueError, KeyError, TypeError):
        result["mode"] = "offline"
    return result
