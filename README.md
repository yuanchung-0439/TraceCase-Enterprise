![TraceCase Enterprise · 文件存取與數位鑑識平台](docs/assets/tracecase.svg)

[![TraceCase CI](https://github.com/yuanchung-0439/relay-redteam/actions/workflows/test.yml/badge.svg)](https://github.com/yuanchung-0439/relay-redteam/actions/workflows/test.yml)
![Python 3.11](https://img.shields.io/badge/Python-3.11-265581)
![FastAPI](https://img.shields.io/badge/API-FastAPI-087369)
![SQLite and PostgreSQL](https://img.shields.io/badge/SQL-SQLite%20%2F%20PostgreSQL-355776)
![Local LLM](https://img.shields.io/badge/Ollama-optional-684fa0)

# TraceCase Enterprise

**主管核准了薪資表下載。主機有沒有送出檔案？送出的是哪一版？能證明文件已經外傳嗎？**

TraceCase 把文件版本、簽核、傳輸與後續調查串在一起。員工提出申請，主管決定是否核准，分析師以事件編號查證交付狀態。每份核准限指定版本使用一次。模型協助提出補查問題，沒有放行權限。

[啟動服務](#啟動服務) · [操作演練](#操作演練) · [系統架構](#系統架構) · [資料模型](#資料模型) · [調查畫布](#調查畫布) · [測試與限制](#測試與限制) · [企業部署藍圖](docs/enterprise/README.md)

![文件中心中三筆不同狀態的申請，以及一次完成回應的事件證據](docs/assets/workspace.png)

## 啟動服務

需要 Python 3.11。以下指令在儲存庫根目錄執行。兩個服務均綁定本機，前端不需建置。

```sh
python3.11 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt -r enterprise/requirements.txt
.venv/bin/python -m enterprise.server --demo
```

開啟 [文件中心 · 8093](http://127.0.0.1:8093)。以另一個終端機啟動[鑑識工作台 · 8090](http://127.0.0.1:8090)。

```sh
.venv/bin/python -m tracecase
```

| 使用情境 | 設定 | 資料位置 |
| --- | --- | --- |
| 快速演練 | `--demo` 允許切換四個測試身分，僅限合成資料 | `data/demo.sqlite3` |
| 個人金鑰 | 省略 `--demo`，首次啟動建立 `data/credentials.json`。在各自的瀏覽器分頁輸入對應金鑰 | `data/documents.sqlite3` |
| PostgreSQL | 金鑰模式設定 `TRACECASE_DATABASE_URL`，使用 `postgresql+psycopg://` 連線字串與專用空資料庫 | 指定的資料庫 |
| 本機模型 | 啟動文件中心時附加 `--model qwen3:4b-instruct`，需已安裝該模型並啟動 Ollama | 僅連接 `127.0.0.1:11434` |
| 事件重建 | `python -m tracecase`，可用 `--db` 指定案件庫 | `data/tracecase.sqlite3` |

> 演練模式無身分驗證。金鑰模式使用單一組織、四個固定帳號。兩者均為本機開發用途，請勿開放到公網或使用真實機密文件。每個文件庫只能啟動一個服務程序。

## 操作演練

| 步驟 | 身分 | 動作及觀察重點 |
| --- | --- | --- |
| 01 | FIN-17 | 空庫點選「建立合成薪資範例」，或自行上傳測試檔。輸入「月結對帳」送出申請。 |
| 02 | MGR-02 | 核對文件版本與用途，按「核准一次」。此時只有授權紀錄。 |
| 03 | FIN-17 | 按「下載一次」。第二次下載需重新申請。換成 FIN-18 可檢查文件隔離。 |
| 04 | FIN-17、MGR-02 | 再次申請並核准，下載前上傳同名新版。原申請變為「版本失效」。 |
| 05 | SOC-04 | 選第一筆申請，核對位元組數，點「研判補查方向」，再匯出 JSONL。 |
| 06 | 調查人員 | 在 8090 新增案件、匯入 JSONL、篩選「閘道」，點事件核對代碼及紀錄編號，加入筆記後匯出 HTML。 |

<details>
<summary>如何判讀這次交付？</summary>

應用程式送出回應後，會記下交給 ASGI 伺服器的位元組數。這項紀錄不能證實用戶端已落盤、帳號本人已閱讀或第三方已收件。收到中斷例外時記為 interrupted，服務重啟時缺少結尾的傳輸記為 unknown。未被觀察到的網路斷線仍可能留下完成紀錄。

</details>

## 系統架構

### 01　執行邊界與資料流

兩個工作區分開存放資料。分析師手動選擇要交接的申請，鑑識工作台不直接查詢文件庫。虛線代表選配的本機模型。

```mermaid
flowchart TB
  subgraph UI["使用者入口"]
    U["員工 · 文件與申請"]
    M["主管 · 簽核"]
    A["分析師 · 事件核對"]
  end
  subgraph GW["文件中心 · 8093"]
    API["FastAPI · 角色與擁有者檢查"]
    TX["SQLAlchemy · 版本與授權交易"]
    DB[("SQLite 或 PostgreSQL")]
    REV["引用核對與補查建議"]
    API --> TX --> DB
    API --> REV
    DB -->|事件| REV
  end
  U & M & A --> API
  REV -.->|事件編號與類型| L["本機 Ollama"]
  API -->|選定申請| J[/"JSONL"/]
  subgraph IR["鑑識工作台 · 8090"]
    N["匯入與正規化"] --> S[("SQLite 案件庫")]
    S --> G["時間軸 · 畫布 · 圖譜"]
    G --> H["HTML 調查報告"]
  end
  J -->|人工匯入| N
  classDef teal fill:#dcf5ed,stroke:#087369,color:#12473f
  classDef blue fill:#eaf2ff,stroke:#4679ac,color:#173b64
  classDef amber fill:#fff1da,stroke:#b77b21,color:#74420a
  style UI fill:#eef3fa,stroke:#a5bad1,color:#183f5d
  style GW fill:#f1f9f7,stroke:#8ebbb2,color:#17463c
  style IR fill:#f1f9f7,stroke:#8ebbb2,color:#17463c
  class U,M,A,H blue
  class API,TX,G teal
  class DB,S,N blue
  class REV,L,J amber
```

### 02　文件授權與傳輸時序

每次新申請都有獨立識別碼。相同員工以相同 nonce 重送相同內容會取回原申請。核准有效期為 15 分鐘。

```mermaid
sequenceDiagram
  autonumber
  actor E as 員工
  participant G as 文件閘道
  participant D as 文件與事件庫
  actor M as 主管
  E->>G: 上傳文件
  G->>D: 保存版本、SHA-256 與發布事件
  E->>G: 指定版本、用途與 nonce
  G->>D: 建立 pending 申請
  M->>G: 核准或駁回
  G->>D: 驗證角色與版本，寫入決策
  E->>G: 兌換下載
  rect rgba(103,194,173,0.12)
    G->>D: 依序鎖定文件與申請
    G->>G: 檢查擁有者、版本、時效、內容摘要
    alt 允許
      G->>D: 提交 streaming 與開始事件
      G-->>E: 分段送出檔案
      G->>D: 寫入結尾及送出量
    else 不符合
      G->>D: 寫入拒絕事件
      G-->>E: 拒絕，無文件內容
    end
  end
```

### 03　申請生命週期

SQLite 使用 BEGIN IMMEDIATE，PostgreSQL 先鎖文件再鎖申請。交易在串流開始前提交，網路傳輸期間不持有資料庫鎖。已開始的傳輸不因後續升版而自動停止。

```mermaid
stateDiagram-v2
  direction LR
  state "待審" as Pending
  state "已核准" as Approved
  state "傳輸中" as Streaming
  state "版本失效" as Invalid
  state "已駁回" as Denied
  state "已過期" as Expired
  state "回應完成" as Completed
  state "傳輸中斷" as Interrupted
  state "結尾未知" as Unknown
  [*] --> Pending
  Pending --> Approved : 主管核准
  Pending --> Denied : 主管駁回
  Pending --> Invalid : 升版
  Approved --> Invalid : 升版
  Approved --> Expired : 超過效期
  Approved --> Streaming : 首次成功兌換
  Streaming --> Completed : 回應送出
  Streaming --> Interrupted : 傳輸例外
  Streaming --> Unknown : 重啟時未結束
```

## 資料模型

### 04　文件版本與事件

每個文件版本以文件 ID 和版號定位。文件以二進位欄位保存在資料庫。下圖表示邏輯關聯，版本與申請的對應由服務交易檢查。

```mermaid
erDiagram
  DOCUMENT ||--|{ VERSION : contains
  DOCUMENT ||--o{ REQUEST : receives
  DOCUMENT ||--|{ EVENT : records
  REQUEST o|--|{ EVENT : traces
  DOCUMENT {
    int id PK
    string owner
    string name
    int version
  }
  VERSION {
    int doc PK
    int version PK
    string digest
    int size
    binary body
  }
  REQUEST {
    int id PK
    int doc FK
    int version
    string owner
    string nonce
    string purpose
    string status
    string approver
    int expires
  }
  EVENT {
    int id PK
    string at
    string actor
    string kind
    int doc
    int version
    int ticket
    int bytes
    string reason
  }
```

| 路由 | 權限 | 回應或副作用 |
| --- | --- | --- |
| GET /api/workspace | 登入身分 | 員工只見自己文件，主管可看用途，分析師不回傳用途 |
| POST /api/documents | 員工 | 上傳原始位元組，以 name 指定檔名。升版帶 doc 與 base |
| POST /api/requests | 文件擁有者 | 以 doc、version、purpose、nonce 建立申請 |
| POST /api/requests/{id}/decision | 主管 | approve 布林值，禁止自批 |
| POST /api/requests/{id}/transfer | 原申請人 | 單次回應或拒絕 |
| GET /api/requests/{id}/events | 分析師 | 該版發布事件與本次申請歷程 |
| POST /api/requests/{id}/review | 分析師 | 核對後的補查方向、事件引用及處理模式 |

### 05　模型使用範圍

[研判模組](enterprise/assistant.py) 從申請歷程取出事件 ID 與事件類型。被拒絕的重複兌換不覆蓋先前的交付結果。文件內容、名稱、申請用途、帳號和金鑰均不放入提示。

```mermaid
flowchart TB
  A["分析師選定申請"] --> B["取生命週期事件"]
  B --> C["伺服器判定預期任務"]
  B --> D{"已設定模型？"}
  D -->|是| E["Ollama · JSON Schema"]
  D -->|否| R["規則建議"]
  E -->|回覆| F{"事件與任務吻合？"}
  C --> F
  F -->|是| G["附引用與待覆核問題"]
  F -->|否| R
  E -->|逾時| R
  G & R --> H["分析師回查事件"]
  classDef a fill:#dcf5ed,stroke:#087369,color:#12473f
  classDef b fill:#fff1da,stroke:#b77b21,color:#74420a
  class A,B,C,G,H a
  class D,F,R,E b
```

模型從「核對端點」「核對簽核」「補查傳輸」三種任務擇一，附上最後事件及繁中提問。服務檢查引用、分類及格式，問題本身仍須人工判讀。模型沒有文件存取權或執行操作的工具。CI 使用替身測試錯誤引用、錯誤分類與服務離線，實機推論另行驗證。

## 調查畫布

### 06　從證據到事件重建

下圖使用鑑識工作台首次啟動時的薪資表異動案件。它含三份合成來源，與文件中心下載範例是兩個獨立案件。

```mermaid
flowchart TB
  A["Windows XML"] --> D["13 筆 UTC 事件"]
  B["檔案 CSV"] --> D
  C["同步 JSONL"] --> D
  D --> F["路徑含 Payroll · 6"]
  D --> K["類型為修改 · 3"]
  F & K --> I["事件交集 · 1"]
  I --> W["同機同帳號前後 120 秒 · 9"]
  W --> G["關聯圖"]
  W --> T["時間軸"]
  G --> T
  T --> R["註記與報告"]
  classDef source fill:#eaf2ff,stroke:#4679ac,color:#173b64
  classDef result fill:#dcf5ed,stroke:#087369,color:#12473f
  class A,B,C,D,F,K,G,T source
  class I,W,R result
```

![調查畫布中的分支查詢與集合交集](docs/dashboard.png)

[畫布實作](web/canvas.mjs) 支援拖曳、分支連線、縮放及範本交換。[流程引擎](tracecase/flow.py) 以拓撲排序拒絕循環，使用事件 ID 取交集與聯集。每次執行保存節點、來源摘要及各步輸出。

<details>
<summary>展開事件關聯圖與來源追溯</summary>

![主機、帳號、程序與檔案關聯](docs/graph.png)

主機、帳號、程序及物件以同一筆紀錄的欄位相連。各類最多顯示前十個實體。圖上的多跳路徑可能跨越多筆事件，需回查時間與來源才能下結論。

![事件時間軸與筆記](docs/timeline.png)

</details>

[調查操作手冊](docs/investigation.md) · [欄位與 API 契約](docs/architecture.md) · [Windows XML](examples/security.xml) · [檔案 CSV](examples/files.csv) · [同步 JSONL](examples/sync.jsonl)

## 測試與限制

### 07　交付驗證

```mermaid
flowchart TB
  P["Push / Pull Request"] --> U["Python 與 Node.js 測試"]
  U --> DB["SQLite 與 PostgreSQL 16<br/>四個請求同時兌換"]
  DB --> B["Chrome · 隔離測試資料"]
  B --> D["文件中心與 JSONL 解析"]
  B --> F["案件畫布與 HTML 報告"]
  B --> S["企業版原型四情境"]
  D & F & S --> OK["GitHub Actions"]
  classDef ok fill:#dcf5ed,stroke:#087369,color:#12473f
  classDef job fill:#eaf2ff,stroke:#4679ac,color:#173b64
  class P,U,DB,B,D,F,S job
  class OK ok
```

```sh
.venv/bin/python -m unittest discover -s tests
npm ci
npm test
```

只有設定專用測試資料庫 `TEST_POSTGRES_URL` 時才會執行 PostgreSQL 並行測試。瀏覽器測試會建立文件與筆記，請依 [CI 工作流程](.github/workflows/test.yml) 使用空白資料庫，勿指向實際案件。

| 已交付 | 目前限制 |
| --- | --- |
| 文件中心與授權交易 | 單組織、固定角色、單程序；每檔最多 5 MiB。僅檢查 TXT、CSV、PDF、XLSX 副檔名，未做內容掃描 |
| 事件時間軸與雜湊核對 | 案件庫與文件庫分離，人工交換 JSONL。未整合不可變儲存、獨立簽章或完整的證據保管鏈 |
| 案件工作台 | 限本機，無多人登入。每案 10,000 筆事件，每流程 20 個節點 |
| 本機研判 | 支援事件引用和補查問題。尚未開放任意案件問答或自然語言自動建圖 |

### 08　企業部署藍圖 · 規劃中

下列是下一階段的部署目標。正式接入企業文件前，需先確認身分來源、受管通路、資料保存政策與調查權限。

```mermaid
flowchart TB
  ID["企業 IdP 與裝置信任"] --> G["文件閘道與政策決策"]
  G --> F["私有物件儲存"]
  F --> C["隔離掃描、分類與遮罩預覽"]
  G --> P[("PostgreSQL 與 Outbox")]
  C --> P
  P --> E["事件處理與對帳"]
  S["端點與檔案伺服器紀錄"] --> E
  E --> V["獨立保全與簽章"]
  E --> A["告警關聯與案件指派"]
  V & A --> W["調查畫布"]
  W --> L["案件授權檢索與引用驗證"]
  L --> H["人工覆核與報告"]
  classDef plan fill:#f1f3f7,stroke:#7186a2,color:#213750,stroke-dasharray:5 3
  class ID,G,F,C,P,E,S,V,A,W,L,H plan
```

[企業規格及驗收情境](docs/enterprise/README.md) · [早期互動原型](docs/enterprise/index.html) · [文件中心原始碼](enterprise/) · [鑑識服務原始碼](tracecase/)
