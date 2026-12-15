# TraceCase 企業文件平台架構

[文件協作與極機密盲審](drive.md) · [快速部署](deploy.md) · [正式環境](production.md) · [安全控制](security.md) · [API](api.md) · [驗收報告](performance/security-release.md)

員工以文件編號與版本申請存取，下載憑證只兌換一次。平台能追溯經過閘道的操作，包含文件上傳、共享、核准、實際傳送和中斷。員工直接使用其他檔案伺服器、轉寄已下載副本或拍攝螢幕，都超出本平台可觀測範圍。

[流程設計中心技術手冊](workflow-studio.md)涵蓋節點參數、分支與匯合、審核狀態機、文件交易、對外事件以及驗收數據。

## 1　部署拓撲與信任邊界

```mermaid
flowchart TB
  subgraph client["使用者端"]
    U["員工 · 主管"]
    S["資安分析師 · 稽核覆核人"]
  end
  U & S -->|HTTPS| TLS["企業反向代理"]
  TLS --> G["FastAPI 文件閘道"]
  G <-->|帳密與 JWT| AC[("scrypt 摘要、角色與單位")]
  G <-.->|選配 OIDC + PKCE| ID["企業 IdP 與身分目錄"]
  G --> P["文件權限 · 單位 · 版本 · 隔離狀態"]
  subgraph inspect["主機內的受控檢測"]
    F["ClamAV · file · PDFium · OCR"]
    D["DLP · 機密詞 · 憑證"]
    C["Presidio · spaCy · 分類器"]
    J["Ollama Judge"]
    F --> D -->|Unix socket| C -->|需覆核| J
  end
  P -->|Office 文件| LO["LibreOffice · 隔離容器<br/>僅 Unix socket"]
  LO -->|暫存 PDF| F
  P --> F
  P --> D
  P --> Q["私人搜尋與引文問答"]
  Q <-->|遮罩文字| L["BGE-M3 / Qwen"]
  G --> R["Redis 工作編號"]
  R --> W["Worker · Langflow lfx"]
  U & S --> ST["流程設計中心 · React Flow"]
  ST --> TLS
  G --> DAG["流程契約 · NetworkX"]
  DAG --> DB
  W --> DAG
  W -->|新版重檢| F
  G & W --> DB[("PostgreSQL · 版本、政策、任務與事件")]
  G --> IN["串流收件 · 個人配額 · 分級簽核"]
  IN --> Z[("Q 待審隔離區")]
  IN & W --> B[("L1 至 L5 · 分級原檔主機")]
  DB --> A["行為分析、關聯圖、案件簽章"]
  G -.-> M["Prometheus · OpenTelemetry"]
  classDef edge fill:#e5efff,stroke:#4571b8,color:#163363
  classDef guard fill:#e3f7f0,stroke:#18856e,color:#12473d
  classDef durable fill:#fff2d6,stroke:#bd842d,color:#694318
  class G,TLS,P edge
  class D,C,F,J guard
  class B,DB durable
```

圖中是企業配置。桌面版預設使用帳密登入與 JWT Cookie，保留 PostgreSQL、MinIO 和 Redis。桌面預設執行格式檢測、OCR、DLP 規則與行為分析。ClamAV、模型防護程序、生成式問答及監控服務需分別配置。開發用 SQLite 可將原始檔存成 BLOB，省略 Redis 時由閘道內的排程執行緒領取工作。

### 帳密登入與撤權

```mermaid
sequenceDiagram
  autonumber
  actor U as 員工
  participant B as 瀏覽器
  participant G as 單一 FastAPI 閘道
  participant D as 帳號資料表
  U->>B: 帳號與密碼
  B->>G: POST /api/auth/login
  G->>D: 讀取個別 salt、摘要與啟用狀態
  G->>G: 限流與 scrypt 比對
  alt 驗證成功
    G->>G: 產生 jti 並以 Ed25519 簽發 JWT
    G-->>B: HttpOnly Cookie · 30 分鐘
    B->>G: Cookie 與寫入操作標記
    G->>G: 驗簽、發行者、受眾、期限與 jti
    G->>D: 核對帳號版本、角色與單位
    G-->>B: 授權範圍內的資料
  else 驗證失敗
    G-->>B: 401 或 429
  end
  B->>G: 登出或修改密碼
  G->>G: 撤銷本次 jti 或更新帳號版本
  G-->>B: 清除登入 Cookie
```

[帳號服務](../enterprise/passwords.py)在資料庫保存獨立的 16 位元組 salt、scrypt 摘要、角色、單位、啟用狀態與隨機版本號。JWT 使用獨立的記憶體簽章金鑰，和案件簽章分開。工作階段最長 30 分鐘，登出撤銷當次登入，修改密碼或停權使該帳號全部舊 JWT 失效。重啟閘道後所有人需重新登入。瀏覽器的 Cookie 由同一主機的分頁共用，並行驗收不同角色請用獨立的瀏覽器設定檔。

## 2　使用者如何完成文件交付

```mermaid
sequenceDiagram
  autonumber
  actor A as 擁有者
  actor B as 同單位員工
  participant G as 文件閘道
  participant S as 檢測與策略
  participant D as 文件庫
  actor M as 主管
  actor R as 獨立覆核人
  A->>G: 上傳或更新版本
  G->>S: 原檔與生效策略版本
  alt 解析失敗、憑證或防毒拒絕
    G-->>A: 終止發布並回傳請求編號
  else 檢測達攔截門檻
    G->>D: 留存攔截收據，維持舊版
  else 等待人工放行
    G->>D: 記錄 Q 區索引與收件簽章
    G-->>A: 回傳待審單號
  else 可使用
    G->>D: 保存原檔、摘要、分級與遮罩預覽
    A->>G: 授予該版本申請資格
    B->>G: 提交用途與一次性申請編號
    M->>G: 核准下載
    opt 申請人單位受限
      G->>D: 建立本筆下載例外
      R->>G: 在原效期內覆核
    end
    B->>G: 兌換授權
    G->>D: 鎖定版本，核對策略、身分、例外、期限、雜湊
    alt 仍符合交付條件
      G-->>B: 串流原始內容
      G->>D: 記錄實際回應量及完成或中斷
    else 權限已失效
      G->>D: 記錄拒絕原因
    end
  end
```

主管核准的效期為 900 秒。受限單位的額外覆核不延長期限。完成回應表示閘道已送出資料，無法證明收件人已讀取或永久保存。

## 3　模型資料路徑

```mermaid
flowchart LR
  U["查詢或文件可讀文字"] --> N["NFKC 正規化"]
  N --> R{"規則檢測"}
  R -->|憑證| X["拒絕"]
  R -->|指令或機密詞| H["查詢拒絕 / 版本隔離"]
  R -->|通過| D["本機個資位置與遮罩副本"]
  D -->|已配置| P["Presidio 中文辨識"]
  P --> M["遮罩後分窗分類"]
  M --> V{"風險判定"}
  V -->|確認高風險| H
  V -->|分歧或灰區| J["本機 Judge"]
  J -->|有風險| H
  J -->|通過| K["授權範圍內的遮罩內容"]
  V -->|低風險| K
  D -.->|本機純規則配置| K
  K --> E["詞組雜湊或 BGE-M3 向量"]
  E --> Q["選出候選句"]
  Q --> L["模型只回傳句子編號"]
  L --> T["驗證結構、重查版本與索引"]
  T --> O["引文、版本、段落"]
```

檢測服務位於受信任主機內，Presidio 需讀取正規化原文以定位個資。分類與 Judge 使用遮罩副本。查找模型取得遮罩問題，回答模型取得遮罩問題和候選句。規則摘錄仍需通過相同權限與來源檢查。模型沒有 SQL、核准或下載工具。

## 4　排程與策略生效

```mermaid
flowchart TB
  F["員工拖入 1–8 個處理模組"] --> T["儲存順序與參數，選取自有文件版本"]
  T -->|試算| V["變更與輸出大小，不發布"]
  T -->|立即或預約| P{"依檢測等級分支"}
  P -->|拒絕| X["停止"]
  P -->|覆核| M["主管或有效代理人"]
  M -->|核准| Q["SQL 佇列"]
  P -->|執行| Q
  Q --> R["Redis 通知與工作租約"]
  R --> W["lfx.Graph 依序串接 TextOperations"]
  W --> S["檢測輸出並核對版本、租約與策略"]
  S -->|通過| N["原子發布新版與事件"]
  S -->|失敗| X
  A["分析師試算並送審"] --> B{"另一名覆核人"}
  B -->|駁回| C["保留現行策略"]
  B -->|核准| D["新增生效版本"]
  D --> E["清空內文索引，撤銷待審與未用下載核准"]
  E --> G["按文件複檢與重新授權"]
  D -.-> S
```

[快速編輯](../enterprise/static/flows.mjs)將有序模組清單存入 tc_policies，送出時複製到 tc_edits。執行器逐步核對大小，另外在子程序中建立 Text Input、Text Operations 與 Text Output，最終結果須與本機預期逐字一致。任務結束清除排程參數，原範本仍屬建立者。

防護策略與員工編輯範本分開儲存。編輯範本無法變更資安門檻。複檢不變更原檔版本，命中隔離條件會撤銷分享並取消未完成的編輯。舊政策回復也要提交新提案。

## 5　技術模組與持久資料

| 功能 | 技術與程式入口 | 保存內容與限制 |
| --- | --- | --- |
| P1 環境與身分 | [passwords](../enterprise/passwords.py)、[deployment](../enterprise/deployment.py)、[identity](../enterprise/identity.py)、[sso](../enterprise/sso.py) | tc_environment 標記企業庫，tc_directory 綁定 issuer 與 subject 的摘要。角色和單位由伺服器映射 |
| P2 資料外洩防護 | [dlp](../enterprise/dlp.py)、[台灣辨識器](../guard/tw.py) | Presidio、中文 spaCy、Luhn、統編檢查、Aho-Corasick、detect-secrets 和熵值。tc_inspections 保存類別與次數 |
| P3 提示注入 | [service](../guard/service.py)、[fusion](../guard/fusion.py)、[security](../enterprise/security.py) | 本機 PyTorch、Transformers、mmBERT、DeBERTa、選配 Prompt Guard 2、Ollama。請求判定省略命中文字 |
| P4 文件安全 | [fileguard](../enterprise/fileguard.py)、[inspection](../enterprise/inspection.py) | ClamAV INSTREAM、libmagic、openpyxl、PDFium、Tesseract。原檔與遮罩預覽分開 |
| P5 策略治理 | [governance](../enterprise/governance.py)、[管理頁](../enterprise/static/governance.mjs) | tc_security_policy 保存提案、基版、覆核人與時間。tc_unit_reviews 綁定下載申請 |
| P6 行為分析 | [analytics](../enterprise/analytics.py) | tc_events 與 tc_http_log 衍生統計，Isolation Forest 與 MLP 自編碼器在記憶體建模 |
| P7 證據關聯 | [ledger](../enterprise/ledger.py)、[cases](../enterprise/cases.py)、[seal](../enterprise/seal.py) | 即時關聯圖查目前事件。案件由獨立流程建立 Ed25519 簽章快照 |
| P8 驗收 | [階段負載](../benchmarks/governance.py)、[標註評測](../benchmarks/labeled.py)、[瀏覽器](../tests/governance.cjs) | 量測吞吐、延遲、誤擋與漏判。GitHub Actions 額外執行 PostgreSQL 及打包測試 |

## 6　事件追查

```mermaid
flowchart LR
  V["文件版本與 SHA-256"] --> E["業務事件 E"]
  E --> A["操作帳號"]
  E --> T["下載申請"]
  E --> H["隔離單"]
  E --> L["交付告警"]
  L --> C["立案、調查與送審"]
  C --> R["覆核與簽章匯出"]
  E --> U["近 24 小時行為特徵"]
  U --> B["歷史基線與風險排序"]
  B -.->|人工追查| V
```

依版本取得最近 200 筆事件。點選「帳號、申請、隔離單、告警」節點可收斂事件。HTTP 紀錄使用路由與數字參數，防護判定另有請求編號。兩種紀錄無法僅靠時間唯一連結。下列鑑識工作台處理外部匯入檔，和閘道即時圖譜使用不同資料庫。

## 7　外部事件鑑識工作台


```mermaid
flowchart LR
  A[XML / CSV / JSONL] --> I[事件解析與 UTC 正規化]
  I --> S[(SQLite)]
  S --> T[事件時間軸]
  S --> D[拓撲排序與集合運算]
  D --> R[節點輸出快照]
  R --> T
  R --> G[SVG 關聯圖]
  G --> T
  T --> N[事件註記]
  N --> S
  S --> H[HTML 調查報告]
```

[本機服務](../tracecase/__main__.py) 使用 ThreadingHTTPServer，每個請求取得獨立的 SQLite 連線。寫入以 BEGIN IMMEDIATE 開啟交易。[資料層](../tracecase/store.py) 將來源原始位元組、雜湊及正規化事件一起提交。原始內容重複或任何有效格式的事件無法解析時，整個來源不寫入。相同檔案可以獨立匯入不同案件。

### 事件欄位

CSV 使用 UTF-8 標題列，JSONL 每行一個物件。所有欄位皆為文字，每欄上限 512 字元。CSV 來源位置為該筆資料結束行號，JSONL 為行號，XML 為事件在檔案中的順序，另存 EventRecordID。

| 欄位 | 必填條件 | 內容 |
| --- | --- | --- |
| at | 必填 | ISO 8601，必須含時區，統一為 UTC，精度至微秒 |
| host | 必填 | 主機名稱 |
| kind | 必填 | login、process、access、create、modify、rename、delete、restore |
| user | 選填 | 建議採用網域與帳號的完整組合，避免同名碰撞 |
| process、pid、parent | 選填 | 程序名稱或路徑、程序編號、父程序名稱 |
| path | 除 login、process 外必填 | 物件名稱或檔案路徑 |
| bytes、reason | 選填 | 文件閘道事件的位元組數與原因代碼，字串格式 |
| code、record | 選填 | 事件類別代碼與來源紀錄編號 |

XML 限 Microsoft-Windows-Security-Auditing 提供者的 Event 或 Events 文件。使用 defusedxml 拒絕 DTD。其他提供者與事件代碼計入略過數。若全部略過則拒收該檔。

| 事件 | 正規化方式 |
| --- | --- |
| [4624](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4624) | login，取 TargetDomainName 與 TargetUserName |
| [4688](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4688) | process，取建立者 SubjectUserName、NewProcessName、NewProcessId 與 ParentProcessName |
| [4663](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4663) | access，取主體、ProcessName、ProcessId 與 ObjectName。未從存取權限推斷內容遭修改 |

### 畫布與歷史

[流程引擎](../tracecase/flow.py) 接受固定操作集合，不執行使用者提供的程式。每個節點有 id、op、value、parents、x、y。來源沒有輸入，聯集與交集至少兩個輸入，其他節點只接受一個。執行前驗證輸入數量、參照與座標，再以 TopologicalSorter 檢查循環並決定順序。

時間窗先將中心事件按主機及帳號分組，排序時間戳後以二分搜尋檢查每筆候選事件。前後邊界皆包含，空帳號只保留原事件，避免無帳號紀錄被串接。對 N 筆事件，單一時間窗的時間上界為 O(N log N)。保存的結果以事件 ID 參照資料庫，後續匯入不會改寫歷史。重新執行採用當前全部來源。

[關聯圖](../web/canvas.mjs) 依一筆事件中的主機、帳號、程序、物件順序連接有值的相鄰欄位。程序按主機及名稱群組，不代表唯一的作業系統程序實例。帳號與路徑按原字串分組，同名路徑可能屬於不同磁碟。每條線保留共同事件 ID，線寬反映事件數。多跳路徑可能結合不同事件，調查時應回查對應來源。

### 本機 API

| 方法 | 路徑 | 行為 |
| --- | --- | --- |
| GET / POST | /api/cases | 列出案件，或以 title 新增 |
| GET | /api/case?case=1 | 取得案件、事件、筆記、來源與執行清單 |
| POST | /api/import?case=1&name=files.csv | 原始檔位元組 |
| GET | /api/verify?case=1 | 對已存原始內容重新計算 SHA-256 |
| POST | /api/note?case=1 | 以 eid 與 note 附加筆記 |
| POST | /api/run?case=1 | 執行 graph 節點陣列 |
| GET | /api/run?case=1&id=1 | 讀取指定案例的歷史流程與結果 |

POST 需要 X-TraceCase 標頭值 1。服務綁定 127.0.0.1，限制 Host 與瀏覽器來源。具有本機存取能力的程式仍可操作 API 或修改 SQLite。資料庫與雜湊同處一個信任邊界，無外部時間戳、數位簽章或獨立保管紀錄。正式鑑識仍需另外保存原始媒體與取得過程。

### 測試範圍

Python 測試涵蓋跨案隔離、重複來源、原始內容變更、無效事件、時區、圖形循環、集合與時間窗。Node.js 測試涵蓋節點分組、來源事件參照、標籤轉義和顯示上限。Playwright 以隔離案件庫操作調查流程，包含變更搜尋路徑、連線、輸出檔、筆記、雜湊檢查及窄螢幕版面。
