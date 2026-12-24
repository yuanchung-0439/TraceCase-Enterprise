"""Typed, bounded workflow definitions. The client never supplies executable code."""

from collections import Counter
from typing import Literal
import hashlib
import json
import re

import httpx
from guard.ollama import endpoint
import networkx as nx
from pydantic import BaseModel, Field

from . import security
from engine import screen as text_screen
from .ledger import Rejected
from .seal import canonical

REGISTRY = {}


def group(category, family, definitions):
    for key, label, *fields in definitions:
        REGISTRY[key] = dict(
            label=label, category=category, family=family, fields=fields
        )


group(
    "觸發器",
    "source",
    [
        ("manual", "手動或預約"),
        ("upload", "上傳新文件"),
        ("update", "上傳新版"),
        ("folder", "移入資料夾", "資料夾路徑"),
        ("restore", "回收桶還原"),
        ("unlock", "解除鎖定"),
        ("grant", "新增分享權限"),
        ("tagged", "手動設定標籤"),
    ],
)
group(
    "文字編輯",
    "process",
    [
        ("replace", "文字替換", "尋找文字", "替換文字"),
        ("append", "追加一行", "文字"),
        ("trim", "去除首尾空白"),
        ("uppercase", "轉成大寫"),
        ("lowercase", "轉成小寫"),
        ("normalize", "標準化字元"),
        ("prefix", "加上標題", "標題"),
        ("template", "套用文件範本", "文字範本，含 {{text}}"),
    ],
)
group(
    "逐行處理",
    "process",
    [
        ("dedup", "移除重複行"),
        ("filter", "保留符合行", "包含文字"),
        ("exclude", "移除符合行", "包含文字"),
        ("sort", "逐行排序"),
        ("clean", "移除空白行"),
        ("first", "取前幾行", "行數"),
        ("last", "取最後幾行", "行數"),
        ("number", "標記行號"),
    ],
)
group(
    "文件與表格",
    "process",
    [
        ("csv", "CSV 欄位投影", "欄名，以逗號分隔"),
        ("amount", "CSV 金額篩選", "欄名", "最低金額"),
        ("sum", "CSV 欄位加總", "數值欄名"),
        ("json", "轉為 JSON 行陣列"),
        ("parse", "解析 PDF／OCR／Excel"),
        ("stats", "統計字數與行數"),
        ("diff", "比對上一版"),
        ("profile", "檢查 CSV 缺值"),
    ],
)
group(
    "安全檢查",
    "process",
    [
        ("antivirus", "ClamAV 重掃"),
        ("dlp", "敏感欄位分析"),
        ("mask", "遮罩個資"),
        ("injection", "檢查提示注入"),
        ("secret", "檢查機密與憑證"),
        ("classify", "核對文件分級"),
        ("snapshot", "版本與策略快照"),
        ("hash", "計算 SHA-256"),
    ],
)
group(
    "知識與模型",
    "process",
    [
        ("summary", "摘要與引用"),
        ("question", "文件問答選句", "問題"),
        ("extract", "擷取日期與金額"),
        ("split", "文字分段", "每段字數"),
        ("retrieve", "詞組檢索", "問題"),
        ("rank", "重新排序", "問題"),
        ("semantic", "向量檢索", "問題"),
        ("context", "組合前幾段", "段數"),
    ],
)
group(
    "條件與路由",
    "branch",
    [
        ("level", "敏感等級 ≥", "L1 至 L5"),
        ("contains", "包含文字", "文字"),
        ("format", "副檔名符合", "txt / csv / pdf / xlsx"),
        ("unit", "所屬部門", "部門代碼"),
        ("large", "文件大小 ≥", "位元組"),
        ("risk", "命中敏感欄位"),
        ("total", "加總金額 ≥", "金額"),
        ("all", "同時包含", "第一個詞", "第二個詞"),
    ],
)
group(
    "流程控制",
    "control",
    [
        ("parallel", "平行分支"),
        ("merge", "匯合一致內容"),
        ("join", "合併分支文字"),
        ("delay", "延後執行", "等待秒數"),
        ("subflow", "共用文字子流程", "個人線性範本編號"),
    ],
)
group("流程控制", "branch", [("any", "任一符合", "第一個詞", "第二個詞")])
group(
    "流程控制",
    "process",
    [("assert", "要求指定文字", "必要文字"), ("forbid", "排除禁用文字", "禁用文字")],
)
group(
    "跨角色簽核",
    "gate",
    [
        ("manager", "部門主管核准"),
        ("analyst", "資安覆核"),
        ("reviewer", "稽核覆核"),
        ("assigned", "指派特定主管", "主管帳號"),
        ("joint", "主管及資安會簽"),
        ("either", "主管或資安擇一"),
        ("triple", "主管、資安及稽核會簽"),
        ("compliance", "資安及稽核會簽"),
    ],
)
group(
    "文件管理",
    "sink",
    [
        ("publish", "檢測並發布新版"),
        ("tag", "設定標籤", "標籤"),
        ("move", "移至資料夾", "資料夾路徑"),
        ("lock", "鎖定文件"),
        ("archive", "移入封存區並鎖定", "資料夾路徑"),
        ("revoke", "撤回全部分享"),
        ("isolate", "資安隔離"),
        ("untag", "移除標籤"),
    ],
)
group(
    "證據與追溯",
    "process",
    [
        ("lineage", "追溯歷次操作"),
        ("cite", "核對原文引用"),
        ("metadata", "格式與容量"),
        ("access", "統計當版分享"),
        ("versions", "歷史版本數量"),
        ("indexinfo", "檢查索引覆蓋"),
        ("folderinfo", "檢查歸檔狀態"),
        ("integrity", "重讀驗證版本完整性"),
    ],
)
group(
    "檢索與交付",
    "sink",
    [
        ("index", "建立私人詞組索引"),
        ("vector", "建立私人向量索引"),
        ("notify", "站內通知", "通知標題"),
        ("report", "稽核報告"),
        ("stop", "停止處理"),
        ("webhook", "發送核准事件", "連接器代碼"),
        ("unindex", "移除私人索引"),
    ],
)
group("檢索與交付", "process", [("keywords", "高頻詞統計", "詞數")])
LFX = {"trim", "uppercase", "lowercase", "replace", "append"}
JOINS = {"merge", "join"}
ROLES = {
    "manager": ["manager"],
    "analyst": ["analyst"],
    "reviewer": ["reviewer"],
    "assigned": ["manager"],
    "joint": ["manager", "analyst"],
    "triple": ["manager", "analyst", "reviewer"],
    "compliance": ["analyst", "reviewer"],
    "either": ["manager", "analyst"],
}


class Node(BaseModel, extra="forbid"):
    id: str = Field(pattern=r"^[a-zA-Z][a-zA-Z0-9_-]{0,47}$")
    kind: str = Field(max_length=32)
    arg: str = Field(default="", max_length=100)
    value: str = Field(default="", max_length=200)
    x: float = Field(default=0, ge=-50000, le=50000)
    y: float = Field(default=0, ge=-50000, le=50000)


class Edge(BaseModel, extra="forbid"):
    source: str = Field(max_length=48)
    target: str = Field(max_length=48)
    port: Literal["next", "yes", "no"] = "next"


class Graph(BaseModel, extra="forbid"):
    name: str = Field(min_length=1, max_length=60, pattern=r"^\S")
    nodes: list[Node] = Field(min_length=2, max_length=100)
    edges: list[Edge] = Field(min_length=1, max_length=200)


def require(value, reason, status=422):
    if not value:
        raise Rejected(reason, status)


def digest(value):
    return hashlib.sha256(canonical(value)).hexdigest()


def validate_node(node):
    spec = REGISTRY.get(node.kind)
    require(spec, "未知模組")
    n = len(spec["fields"])
    require(
        bool(node.arg.strip()) == (n > 0) and (n > 0 or not node.arg),
        f"{spec['label']} 參數不符",
    )
    if n < 2:
        require(not node.value, "多餘參數")
    elif node.kind != "replace":
        require(node.value.strip(), "缺少第二個參數")
    require((node.arg + node.value).isprintable() or not n, "參數不可含控制字元")
    k, a = node.kind, node.arg
    if k == "level":
        require(a in ("L1", "L2", "L3", "L4", "L5"), "分級需為 L1 至 L5")
    if k == "format":
        require(a in ("txt", "csv", "pdf", "xlsx"), "副檔名不支援")
    if k == "replace":
        require(a != node.value, "請指定相異的替換內容")
    if k == "template":
        require(a.count("{{text}}") == 1, "範本需有一個 {{text}}")
    if k in ("move", "folder", "archive"):
        require(
            len(a) <= 96
            and a == a.strip()
            and all(t.strip() not in ("", ".", "..") for t in a.split("/")),
            "資料夾路徑無效",
        )
    if k == "webhook":
        require(re.fullmatch("[A-Z][A-Z0-9_]{0,31}", a), "請填寫管理者設定的連接器代碼")
    limits = {
        "first": (1, 10000),
        "last": (1, 10000),
        "keywords": (1, 50),
        "delay": (1, 86400),
        "split": (100, 4000),
        "large": (1, 9999999999),
        "context": (1, 20),
        "subflow": (1, 2147483647),
    }
    if k in limits:
        lo, hi = limits[k]
        require(
            re.fullmatch("[0-9]{1,10}", a) and lo <= int(a) <= hi,
            f"請填 {lo} 至 {hi} 的整數",
        )
    if k in ("amount", "total"):
        require(
            re.fullmatch(
                r"-?[0-9]{1,15}(?:\.[0-9]{1,4})?", node.value if k == "amount" else a
            ),
            "請填金額",
        )


def compile_graph(spec, *, screen=False):
    graph = nx.DiGraph()
    nodes = {n.id: n for n in spec.nodes}
    require(len(nodes) == len(spec.nodes), "節點編號重複")
    for node in nodes.values():
        validate_node(node)
        graph.add_node(node.id)
    for edge in spec.edges:
        require(edge.source in nodes and edge.target in nodes, "連線指向不存在的節點")
        require(not graph.has_edge(edge.source, edge.target), "重複連線")
        graph.add_edge(edge.source, edge.target, port=edge.port)
    require(nx.is_directed_acyclic_graph(graph), "流程不可循環")
    require(
        sum(REGISTRY[n.kind]["family"] == "source" for n in spec.nodes) == 1,
        "需要一個觸發器",
    )
    for key, node in nodes.items():
        k = node.kind
        family = REGISTRY[k]["family"]
        count = graph.in_degree(key)
        require(
            (
                count == 0
                if family == "source"
                else 2 <= count <= 8
                if k in JOINS
                else count == 1
            ),
            f"{key} 輸入連線不符",
        )
        out = Counter(e["port"] for _, _, e in graph.out_edges(key, data=True))
        valid = (
            {"yes": 1, "no": 1}
            if family == "branch"
            else {}
            if family == "sink"
            else {"next": 1}
        )
        require(
            (
                set(out) == {"next"} and 2 <= out["next"] <= 8
                if k == "parallel"
                else out == valid
            ),
            f"{key} 輸出連線不完整",
        )
    # Every parallel arm has to reconverge before a side effect can occur.
    for key, node in nodes.items():
        if node.kind == "parallel":
            leaves = [
                {i for i in nx.descendants(graph, c) | {c} if graph.out_degree(i) == 0}
                for c in graph.successors(key)
            ]
            require(all(x == leaves[0] for x in leaves), "平行分支必須匯合")
    for key, n in nodes.items():
        if n.kind in ("isolate", "webhook"):
            # Every path to this terminal must cross a mandatory analyst gate.
            reduced = graph.copy()
            reduced.remove_nodes_from(
                i
                for i, x in nodes.items()
                if x.kind in ("analyst", "joint", "triple", "compliance")
            )
            start = next(
                i for i, x in nodes.items() if REGISTRY[x.kind]["family"] == "source"
            )
            require(
                not nx.has_path(reduced, start, key),
                "隔離或外部事件前需有資安核准關卡",
                403,
            )
    if screen:
        screen_parameters(spec)
    return graph, nodes, list(nx.topological_generations(graph))


def screen_parameters(spec, policy=None):
    # Thresholds and counters have already passed strict numerical validation.
    # The free-text redactor masks all four-digit sequences, including amounts.
    numeric = {
        "total",
        "first",
        "last",
        "large",
        "context",
        "delay",
        "split",
        "subflow",
        "keywords",
    }
    values = {spec.name}
    for node in spec.nodes:
        if node.arg and node.kind not in numeric:
            values.add(node.arg)
        if node.value and node.kind != "amount":
            values.add(node.value)
    for value in values:
        require(
            value.isprintable()
            and security.checked(value, "tool", policy=policy)
            == text_screen.normalize(value),
            "流程名稱或文字參數含遮罩資料或控制字元",
            403,
        )


def linear(name, steps):
    nodes = [
        dict(id=f"n{i}", kind=k, x=50 + (i % 4) * 250, y=60 + (i // 4) * 180)
        for i, k in enumerate(steps)
    ]
    return Graph(
        name=name,
        nodes=nodes,
        edges=[dict(source=a["id"], target=b["id"]) for a, b in zip(nodes, nodes[1:])],
    )


def plan(prompt, model):
    safe = security.question(prompt)
    choices = [
        "trim",
        "dedup",
        "clean",
        "mask",
        "dlp",
        "injection",
        "secret",
        "hash",
        "stats",
        "summary",
        "extract",
        "manager",
        "analyst",
        "reviewer",
        "joint",
    ]
    steps = []
    mode = "rules"
    if model:
        schema = {
            "type": "object",
            "properties": {
                "steps": {
                    "type": "array",
                    "items": {"type": "string", "enum": choices},
                    "minItems": 1,
                    "maxItems": 8,
                }
            },
            "required": ["steps"],
            "additionalProperties": False,
        }
        try:
            response = httpx.post(
                endpoint("chat"),
                trust_env=False,
                timeout=45,
                json=dict(
                    model=model,
                    stream=False,
                    format=schema,
                    options={"temperature": 0},
                    messages=[
                        dict(
                            role="system",
                            content="Choose processing steps in order. Return only steps. manager=主管, analyst=資安覆核, reviewer=稽核, joint=會簽, mask=遮罩, dlp=個資檢查.",
                        ),
                        dict(role="user", content=safe),
                    ],
                ),
            )
            response.raise_for_status()
            result = json.loads(response.json()["message"]["content"])
            candidate = result["steps"]
            if (
                isinstance(candidate, list)
                and 1 <= len(candidate) <= 8
                and all(k in choices for k in candidate)
            ):
                steps = candidate
                mode = "ollama"
        except (httpx.HTTPError, ValueError, KeyError, TypeError):
            pass
    if not steps:
        words = {
            "空白": "trim",
            "重複": "dedup",
            "個資": "dlp",
            "遮罩": "mask",
            "注入": "injection",
            "摘要": "summary",
            "統計": "stats",
            "金額": "extract",
            "主管": "manager",
            "資安": "analyst",
            "稽核": "reviewer",
            "會簽": "joint",
        }
        steps = [
            v
            for _, v in sorted(
                (safe.index(k), v) for k, v in words.items() if k in safe
            )
        ][:8] or ["dlp", "manager"]
    draft = linear("流程草稿", ["manual", *steps, "report"])
    compile_graph(draft)
    return dict(mode=mode, graph=draft.model_dump())
