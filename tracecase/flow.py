"""Deterministic set operations over case-local event IDs."""

from bisect import bisect_left
from collections import defaultdict
from datetime import datetime
from graphlib import TopologicalSorter, CycleError

DEFAULT = [
    dict(id=1, op="source", value="", parents=[], x=24, y=148),
    dict(id=2, op="path", value="Payroll", parents=[1], x=242, y=42),
    dict(id=3, op="kind", value="modify", parents=[1], x=242, y=254),
    dict(id=4, op="intersect", value="", parents=[2, 3], x=464, y=148),
    dict(id=5, op="context", value="120", parents=[4], x=684, y=148),
]
FIELDS = ("host", "user", "process", "path", "kind", "source_name")


def execute(nodes, events):
    if not isinstance(nodes, list) or not 1 <= len(nodes) <= 20:
        raise ValueError("畫布須有 1 至 20 個節點")
    by_id = {}
    for node in nodes:
        if (
            not isinstance(node, dict)
            or type(node.get("id")) is not int
            or not 1 <= node["id"] <= 99999
        ):
            raise ValueError("節點編號無效")
        i = node["id"]
        op, parents, value = node.get("op"), node.get("parents"), node.get("value")
        if (
            i in by_id
            or not isinstance(parents, list)
            or not all(type(p) is int for p in parents)
            or len(set(parents)) != len(parents)
        ):
            raise ValueError("節點或輸入重複")
        if (
            op not in (*FIELDS, "source", "union", "intersect", "context")
            or not isinstance(value, str)
            or len(value) > 512
        ):
            raise ValueError("未知操作或參數過長")
        if not all(
            type(node.get(k)) is int and 0 <= node[k] <= 5000 for k in ("x", "y")
        ):
            raise ValueError("畫布座標無效")
        count = len(parents)
        if not (
            count == 0
            if op == "source"
            else count >= 2
            if op in ("union", "intersect")
            else count == 1
        ):
            raise ValueError(f"節點 {i} 的輸入數量不符")
        if op in FIELDS and not value.strip():
            raise ValueError(f"節點 {i} 缺少條件")
        by_id[i] = node
    if any(p not in by_id for n in nodes for p in n["parents"]):
        raise ValueError("找不到輸入節點")
    try:
        order = list(
            TopologicalSorter(
                {i: n["parents"] for i, n in by_id.items()}
            ).static_order()
        )
    except CycleError as exc:
        raise ValueError("流程包含循環，請修改連線") from exc
    lookup = {e["id"]: e for e in events}
    results = {}
    for i in order:
        op = by_id[i]["op"]
        value = by_id[i]["value"].strip().casefold()
        inputs = [results[p] for p in by_id[i]["parents"]]
        if op == "source":
            ids = set(lookup)
        elif op == "union":
            ids = set.union(*inputs)
        elif op == "intersect":
            ids = set.intersection(*inputs)
        elif op == "context":
            if not value.isdecimal() or not 0 <= int(value) <= 86400:
                raise ValueError("時間窗需為 0 至 86400 秒")
            window = int(value)
            groups = defaultdict(list)
            ids = inputs[0].copy()
            for e in events:
                if e["id"] in ids and e["user"]:
                    groups[(e["host"].casefold(), e["user"].casefold())].append(
                        datetime.fromisoformat(e["at"]).timestamp()
                    )
            for times in groups.values():
                times.sort()
            for e in events:
                times = groups.get((e["host"].casefold(), e["user"].casefold()))
                if times:
                    at = datetime.fromisoformat(e["at"]).timestamp()
                    pos = bisect_left(times, at - window)
                    if pos < len(times) and times[pos] <= at + window:
                        ids.add(e["id"])
        else:
            ids = {
                key
                for key in inputs[0]
                if (
                    lookup[key][op].casefold() == value
                    if op == "kind"
                    else value in lookup[key][op].casefold()
                )
            }
        results[i] = ids
    return {
        str(i): [e["id"] for e in events if e["id"] in ids]
        for i, ids in results.items()
    }
