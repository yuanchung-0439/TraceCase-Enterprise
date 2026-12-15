"""Export the developer contract without enabling public API discovery."""

import json
import tempfile
from pathlib import Path

from .server import make_app

ENDPOINTS = {
    "setupAccount": ("public", "初始化空白桌面文件庫的管理員", "ok:bool"),
    "adminDirectory": (
        "admin",
        "部門、人員與管理異動紀錄",
        "departments:list members:list history:list",
    ),
    "adminDepartment": ("admin", "建立或重新命名部門", "ok:bool"),
    "adminCreate": ("admin", "建立人員並指派職務", "ok:bool"),
    "adminUpdate": ("admin", "調整部門、職務、密碼與登入狀態", "ok:bool"),
    "peers": (
        "authenticated",
        "列出可分享的同部門成員",
        "[name:str label:str role:str]",
    ),
    "peerFeedback": ("authenticated", "回覆指定版本的交辦", "state:str"),
    "studioCatalog": (
        "authenticated",
        "可用節點、流程版本與事件綁定",
        "registry:dict versions:list bindings:list",
    ),
    "studioPlan": ("authenticated", "生成不執行的流程草稿", "mode:str graph:dict"),
    "studioCheck": (
        "authenticated",
        "檢查節點與連線，回傳拓撲層級",
        "waves:list digest:str",
    ),
    "studioSave": ("authenticated", "另存不可變更的流程版本", "id:int digest:str"),
    "studioDecision": ("manager,reviewer", "部門範本覆核", "state:str"),
    "studioBinding": ("authenticated", "綁定或移除個人事件觸發器", "enabled:bool"),
    "studioPreview": (
        "authenticated",
        "模擬流程與簽核關卡",
        "timeline:list terminal:str size:int excerpt:str",
    ),
    "studioStart": ("authenticated", "依指定版本建立批次任務", "jobs:list due:int"),
    "studioRuns": (
        "authenticated",
        "執行紀錄與本人待審關卡",
        "[job:int flow:int name:str actor:str doc:int version:int state:str due:int started:int? finished:int? created:int result:str? timeline:list waiting:dict votes:list digest:str revision:int source:str delivery:str? canReview:bool]",
    ),
    "studioAction": ("authenticated", "簽核、退回、暫停、繼續或取消", "state:str"),
    "studioEvents": ("authenticated", "工作狀態更新串流", ""),
    "studioReport": ("authenticated", "匯出簽章流程證據", "payload:dict signature:str"),
    "signIn": ("public", "以帳密登入及設定 JWT Cookie", "user:str expires:int"),
    "signOut": ("authenticated", "撤銷目前 JWT", "ok:bool"),
    "changePassword": ("authenticated", "更新密碼並撤銷全部登入", "ok:bool"),
    "policyHistory": (
        "analyst,reviewer",
        "防護策略與服務狀態",
        "revision:int spec:dict history:list exceptions:list services:dict",
    ),
    "proposePolicy": ("analyst", "提出策略變更或回復舊版", "id:int state:str"),
    "reviewPolicy": ("reviewer", "核准或駁回策略變更", "id:int state:str"),
    "reviewException": ("reviewer", "覆核單筆單位下載例外", "id:int state:str"),
    "trialPolicy": (
        "analyst,reviewer",
        "試算文字防護",
        "action:str fields:dict classifier:dict",
    ),
    "evidenceGraph": (
        "analyst",
        "取得文件版本關聯圖",
        "root:str digest:str nodes:list edges:list truncated:bool",
    ),
    "rescanVersion": (
        "analyst",
        "依現行策略重新檢測版本",
        "level:str held:bool revision:int",
    ),
    "securityReport": (
        "analyst,reviewer",
        "查詢防護判定與隔離紀錄",
        "policy:str rpm:int parallel:int pending:list resolved:list decisions:list",
    ),
    "contain": ("analyst", "隔離當前文件版本", "id:int state:str"),
    "release": ("reviewer", "覆核並解除隔離", "id:int state:str"),
    "organize": ("authenticated", "批次整理文件", "ids:list action:str"),
    "trash": (
        "authenticated",
        "回收桶",
        "[id:int name:str folder:str version:int owner:str]",
    ),
    "compare": (
        "authenticated",
        "比較已發布版本",
        "versions:list changed:bool lines:list count:int",
    ),
    "answer": ("authenticated", "跨文件引用與摘要", "mode:str citations:list"),
    "design": ("authenticated", "儲存條件流程", "id:int"),
    "flows": ("authenticated", "取得流程", "[id:int spec:dict]"),
    "previewFlow": (
        "authenticated",
        "試算變更與分流",
        "route:str changes:list size:int",
    ),
    "executeFlow": ("authenticated", "執行指定版本流程", "id:int state:str due:int"),
    "inbox": ("authenticated", "覆核佇列", "reviews:list delegations:list"),
    "resolve": ("authenticated", "處理編輯簽核", "state:str"),
    "delegate": ("manager", "設定或撤回代理", "agent:str expires:int"),
    "behavior": (
        "analyst",
        "帳號行為基線",
        "[actor:str downloads:int denied:int baseline:float score:int evidence:list signals:dict bytes:int night:int distinct:int cross_unit:int]",
    ),
    "health": ("analyst", "資料庫與工作狀態", "ok:bool queue:str jobs:dict"),
    "config": (
        "public",
        "取得登入方式及模型",
        "setup:bool demo:bool production:bool model:str? directory:bool embedding:str? sso:bool password:bool session:bool",
    ),
    "workspace": (
        "authenticated",
        "取得角色工作區",
        "user:str role:str documents:list requests:list unit:str? personal:bool?",
    ),
    "authorize": ("public", "轉向企業登入", ""),
    "callback": ("public", "驗證回呼並建立工作階段", ""),
    "logout": ("public", "清除瀏覽器登入", "ok:bool"),
    "indexing": ("authenticated", "建立或移除文件內文索引", "parts:int model:str?"),
    "lookup": ("authenticated", "查找授權文件", "filters:dict hits:list"),
    "tag": ("authenticated", "修改文件標籤", "tags:str"),
    "edit": ("authenticated", "建立文字編輯排程", "id:int due:int state:str"),
    "tasks": (
        "authenticated",
        "查詢最近 100 筆編輯",
        "[id:int actor:str doc:int version:int due:int state:str result:str? started:int? finished:int? repeat:str? remaining:int?]",
    ),
    "cancel": ("authenticated", "取消尚未執行的編輯", "id:int"),
    "activity": (
        "analyst",
        "查詢操作紀錄",
        "[id:int at:str actor:str method:str route:str target:str status:int ms:int]",
    ),
    "publish": (
        "authenticated",
        "串流接收、隔離檢測與文件入庫",
        "receipt:int state:str doc:int? version:int? level:str digest:str held:bool",
    ),
    "changeProtection": (
        "authenticated",
        "交由指定人員覆核防禦等級變更",
        "receipt:int state:str route:list",
    ),
    "driveHome": (
        "authenticated",
        "可見收件紀錄與上傳政策",
        "receipts:list settings:list people:list approvers:list? levels:dict? publicPrefix:str?",
    ),
    "driveRule": (
        "manager,analyst",
        "設定上傳限制及分級管控",
        "id:int scope:str target:str",
    ),
    "driveVote": (
        "authenticated",
        "依關卡核准、退回或撤銷上傳",
        "state:str doc:int? version:int?",
    ),
    "driveRecheck": (
        "authenticated",
        "擁有者重新送檢舊版待審媒體，保留原分級下限",
        "receipt:int state:str doc:int? version:int? level:str digest:str held:bool",
    ),
    "driveReport": (
        "authenticated",
        "匯出簽章收件與放行軌跡",
        "payload:dict signature:str",
    ),
    "reader": (
        "authenticated",
        "依版本權限讀取安全文字，layout=true 優先顯示逐頁版面或表格",
        "mode:str text:str page:int pages:int watermark:str image:str? rows:list? notice:str?",
    ),
    "comments": (
        "authenticated",
        "本人或共用版本的討論串",
        "[id:int actor:str created:str body:str]",
    ),
    "comment": (
        "authenticated",
        "新增文件版本留言",
        "[id:int actor:str created:str body:str]",
    ),
    "grant": ("authenticated", "分享指定版本、交辦審閱或撤回授權", "granted:bool"),
    "preview": ("authenticated", "取得遮罩預覽", "lines:list watermark:str"),
    "apply": ("authenticated", "申請下載", "id:int"),
    "decide": ("manager", "核准或駁回", "status:str"),
    "download": ("authenticated", "兌換單次下載", ""),
    "events": (
        "analyst",
        "取得申請證據",
        "[id:int at:str actor:str kind:str doc:int version:int ticket:int? bytes:int? reason:str?]",
    ),
    "review": (
        "analyst",
        "研判補查方向",
        "mode:str outcome:str citations:list task:str model:str? question:str?",
    ),
    "alerts": (
        "analyst,reviewer",
        "取得告警及案件佇列",
        "[id:int at:str actor:str ticket:int rule:str state:str]",
    ),
    "action": (
        "analyst,reviewer",
        "執行立案、送審、退回或結案",
        "schema:str case:int rule:str ticket:int doc:int version:int digest:str scan:dict? events:list history:list state:str",
    ),
    "detail": ("analyst,reviewer", "取得驗章後的案件", ""),
    "draft": ("analyst", "將問題轉成調查草稿", "group:str mode:str"),
    "run": (
        "analyst,reviewer",
        "查詢快照事件及重算統計",
        "group:str actor:str matched:list citations:list summary:str",
    ),
    "report": ("analyst,reviewer", "取得結案簽章報告", "signature:str payload:dict"),
}


def response_schema(fields):
    properties = {}
    for pair in fields.strip("[]").split():
        name, kind = pair.split(":")
        entry = {
            "type": {
                "int": "integer",
                "float": "number",
                "str": "string",
                "bool": "boolean",
                "list": "array",
                "dict": "object",
            }[kind.rstrip("?")]
        }
        if entry["type"] == "array":
            entry["items"] = {}
        if kind.endswith("?"):
            entry["type"] = [entry["type"], "null"]
        properties[name] = entry
    schema = {"type": "object", "properties": properties}
    return {"type": "array", "items": schema} if fields.startswith("[") else schema


def contract():
    with tempfile.TemporaryDirectory() as tmp:
        app = make_app("sqlite:///" + tmp + "/contract.db", demo=True)
        spec = app.openapi()
        app.state.ledger.engine.dispose()
    spec["components"]["securitySchemes"] = {
        "access": {"type": "http", "scheme": "bearer"}
    }
    spec["components"]["securitySchemes"]["browser"] = {
        "type": "apiKey",
        "in": "cookie",
        "name": "tc_session",
    }
    spec["components"]["securitySchemes"]["passwordJWT"] = {
        "type": "apiKey",
        "in": "cookie",
        "name": "tc_jwt",
    }
    spec["security"] = [{"access": []}, {"browser": []}, {"passwordJWT": []}]
    binary = {
        "application/octet-stream": {"schema": {"type": "string", "format": "binary"}}
    }
    spec["paths"].pop("/canvas.mjs", None)
    spec["paths"].pop("/metrics", None)
    for path, operations in spec["paths"].items():
        for operation in operations.values():
            key = operation["operationId"].split("_")[0]
            roles, summary, fields = ENDPOINTS[key]
            operation.update(operationId=key, summary=summary, tags=roles.split(","))
            if roles == "admin":
                operation["security"] = [{"passwordJWT": []}]
            if roles == "public":
                operation["security"] = []
            if key in (
                "signIn",
                "signOut",
                "changePassword",
                "setupAccount",
                "adminCreate",
                "adminUpdate",
                "adminDepartment",
            ):
                operation["parameters"] = [
                    *operation.get("parameters", []),
                    {
                        "name": "X-TraceCase",
                        "in": "header",
                        "required": True,
                        "schema": {"type": "string", "enum": ["1"]},
                    },
                ]
                if key not in ("signIn", "setupAccount"):
                    operation["security"] = [{"passwordJWT": []}]
            if key == "publish":
                operation["requestBody"] = {"required": True, "content": binary}
            responses = operation["responses"]
            code = "202" if key == "edit" else "200"
            schema = response_schema(
                ENDPOINTS["action"][2] if key == "detail" else fields
            )
            responses[code]["content"] = (
                binary
                if key == "download"
                else {"application/json": {"schema": schema}}
            )
            if key == "studioEvents":
                responses["200"]["content"] = {
                    "text/event-stream": {"schema": {"type": "string"}}
                }
            if key in ("authorize", "callback"):
                responses.pop("200")
                responses["303"] = {
                    "description": "重新導向",
                    "headers": {"Location": {"schema": {"type": "string"}}},
                }
            responses[
                code if key not in ("authorize", "callback") else "303"
            ].setdefault("headers", {})["X-Request-ID"] = {"schema": {"type": "string"}}
            if key in (
                "signIn",
                "changePassword",
                "lookup",
                "indexing",
                "answer",
                "draft",
                "review",
                "trialPolicy",
                "studioPlan",
                "studioPreview",
            ):
                responses["429"] = {
                    "description": "登入驗證次數或並行數達上限"
                    if key in ("signIn", "changePassword")
                    else "模型使用量或同時執行數達上限"
                }
            for status, reason in {
                "401": "未登入",
                "403": "拒絕存取",
                "404": "資源不存在",
                "409": "版本或狀態衝突",
                "413": "長度錯誤",
                "422": "資料未通過驗證",
                "503": "儲存或安全檢測服務無法使用",
            }.items():
                responses[status] = {
                    "description": reason,
                    "content": {
                        "application/json": {
                            "schema": {"$ref": "#/components/schemas/Error"}
                        }
                    },
                }
    spec["components"]["schemas"]["Error"] = {
        "type": "object",
        "properties": {
            "detail": {
                "oneOf": [
                    {"type": "string"},
                    {"type": "array", "items": {"type": "object"}},
                ]
            }
        },
    }
    return spec


if __name__ == "__main__":
    Path("docs/openapi.json").write_text(
        json.dumps(contract(), ensure_ascii=False, indent=2) + "\n"
    )
