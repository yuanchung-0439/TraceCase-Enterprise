![TraceCase Enterprise · 企業文件管理平台](docs/assets/tracecase.svg)

[![TraceCase CI](https://github.com/yuanchung-0439/TraceCase-Enterprise/actions/workflows/test.yml/badge.svg)](https://github.com/yuanchung-0439/TraceCase-Enterprise/actions/workflows/test.yml)
![Python 3.11](https://img.shields.io/badge/Python-3.11-265581)
![FastAPI](https://img.shields.io/badge/API-FastAPI-087369)
![SQLite and PostgreSQL](https://img.shields.io/badge/SQL-SQLite%20%2F%20PostgreSQL-355776)
![Local LLM](https://img.shields.io/badge/Ollama-optional-684fa0)

# TraceCase Enterprise ｜ 企業文件管理平台

> **新平台**　以部門空間為中心，可以多人線上編輯 Office 文件、討論交辦、搜尋內文，並經過簽核蓋上公司簽章。C# 管理權限與流程，Python 檢測檔案，兩台 API 同時服務。執行 `deploy/up.sh` 後開啟 <http://127.0.0.1:8096>。目前適合試用，不可存放正式機密文件。[啟動、操作與限制](docs/platform.md) · [從舊平台切換與正式上線](docs/go-live.md) · [重新設計方案](docs/superpowers/specs/2026-12-24-enterprise-document-platform-redesign-design.md)
>
> 以下說明的是舊平台（8095），兩者的資料互不相通。

上傳前在「防禦等級」選擇 L1 至 L5，或保留「自動判定」。把文件拖進「我的文件」，檢測與入庫政策通過就能在同一頁閱讀。從名單選擇同部門主管或同事，按「分享」開放目前版本，或按「交辦審閱」請對方回覆。對方可在「與我共用」找到待審閱文件，留下版本留言、同意或退回。

管理員從「組織與權限」建立部門與帳號、指派主管、資安人員及獨立稽核。資安人員可調整入庫條件、檢查上傳紀錄或隔離已入庫的版本。極機密文件由主管和獨立稽核分別確認，審核畫面不提供原文。

點選文件可在右側直接預覽。按兩下檔名或按「放大預覽」，即可翻閱 Word、PowerPoint、Excel 和 PDF 的列印版面。CSV、TSV 可切換表格與文字，圖片直接顯示，純文字支援分頁。需遮罩的 Office 文件改用安全文字。詳見[支援格式與預覽流程](docs/drive.md#預覽方式與舊文件)及[並行測試](docs/performance/README.md#文件預覽)。

![文件中心的批次入庫清單與遮罩閱讀](docs/assets/drive.png)

**文件中心**　[開啟本機工作區](http://127.0.0.1:8095) · [入庫流程、權限和極機密盲審](docs/drive.md) · [分區儲存設定](examples/vaults.json) · [負載數據](docs/performance/drive.json) · [ClamAV、Presidio 與本機模型驗收](docs/protected-desktop.md)

[Mac 與 Windows 一鍵部署](docs/deploy.md) · [Python 啟動](#啟動服務) · [差旅規範改版](#差旅規範改版) · [文件查找與排程](#文件查找與排程) · [工作節點與復原](#工作節點與復原) · [技術架構](#技術架構與程式位置) · [操作演練](#操作演練) · [告警與覆核](#告警與覆核) · [容器環境](#本機容器環境) · [資料模型](#資料模型) · [調查畫布](#調查畫布)

**設計與驗收**　[流程設計中心](docs/workflow-studio.md) · [全平台架構圖](docs/architecture.md) · [資安技術與控制流程](docs/security.md) · [API 手冊](docs/api.md) · [OpenAPI](docs/openapi.json) · [企業部署](docs/production.md) · [資安 P1–P8 評測](docs/performance/security-release.md) · [歷次壓測](docs/performance/README.md)

## 調整文件防禦等級

選取已入庫文件，展開「申請調整防禦等級」，選擇目標等級與審核人。可指定同部門主管或資安人員。審核者在「入庫審核」檢視分級變更，無須另外分享原文。調級完成會重新核對檔案摘要並切換儲存分區，保留版本號，撤銷舊分享。涉及 L5 的異動由主管及獨立稽核雙人盲審。

[上傳分級、調級與權限失效流程](docs/drive.md#上傳前選級與入庫後調級)

## 部門與帳號管理

![在組織與權限篩選部門與調整成員職務](docs/assets/organization.png)

[管理步驟與職責範圍](docs/drive.md#組織與權限) · [後台 API](docs/api.md#身分與目錄) · [五部門驗收和壓力測試](docs/performance/README.md#部門協作與直接閱讀)

## 流程設計中心

選取文件後開啟「流程設計中心」。在「快速編輯」點選或拖曳步驟、試算、設定排程，也能將文件、步驟與分級條件一鍵帶入「進階畫布」。需要多分支、會簽或事件觸發時，再於畫布補上節點、儲存版本與試跑。主管、資安與稽核人員在「執行與簽核」處理各自的關卡，結案後可由建立者下載簽章報告。

![流程設計中心中的機敏文件分級覆核](docs/assets/studio.png)

[費用核銷會簽範例](examples/expense-workflow.json)可直接匯入。上傳含 `amount` 欄的 CSV 後，流程按合計金額選擇主管或雙人會簽，兩條路徑匯合後平行檢查提示注入及計算雜湊。流程以稽核報告結束，原文件維持原版。

[操作步驟與 96 個模組](docs/workflow-studio.md) · [流程 API](docs/api.md#流程設計中心) · [壓測及模型驗證](docs/workflow-studio.md#效能與驗收數據)

## 平台架構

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
  P --> F
  P --> D
  P --> Q["私人搜尋與引文問答"]
  Q <-->|遮罩文字| L["BGE-M3 / Qwen"]
  G --> R["Redis 工作編號"]
  R --> W["Worker · Langflow lfx"]
  U & S --> ST["流程設計中心 · 快速編輯與進階畫布"]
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

![文件中心中三筆不同狀態的申請，以及一次完成回應的事件證據](docs/assets/workspace.png)

## 一鍵部署

先安裝並啟動 Docker Desktop，解壓縮完整專案，雙擊對應的啟動檔。也可從 [GitHub Actions](https://github.com/yuanchung-0439/TraceCase-Enterprise/actions/workflows/test.yml) 成功的執行紀錄下載 `tracecase-desktop`，將其中的 `TraceCase-Desktop.zip` 再解壓一次，開啟「開始使用.html」。另附「架構與資安手冊.html」，可離線瀏覽 28 張技術圖、API 與評測結果。雙擊啟動後進入[文件中心](http://127.0.0.1:8095)。空白桌面文件庫會顯示「建立首位管理員」，已有帳號可直接登入。

| 系統 | 啟動 | 停止並保留資料 |
| --- | --- | --- |
| macOS | [TraceCase.command](TraceCase.command) | [Stop-TraceCase.command](Stop-TraceCase.command) |
| Windows | [TraceCase.cmd](TraceCase.cmd) | [Stop-TraceCase.cmd](Stop-TraceCase.cmd) |

[部署手冊](docs/deploy.md) 說明首次安裝、角色切換、驗收、更新與故障排除。容器版及直接執行的 Python 版共用預設入口，請擇一啟動。桌面版可透過 [防護部署設定](docs/protected-desktop.md) 接入 ClamAV、中文 Presidio、雙分類器、Qwen 與 BGE-M3。

## 啟動服務

需要 Python 3.11 及系統 file 命令。圖片與掃描檔需要 Tesseract 及對應語言資料。以下指令在儲存庫根目錄執行。兩個服務均綁定本機，前端不需建置。

```sh
python3.11 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt -r enterprise/requirements.txt -r enterprise/flow-requirements.txt
.venv/bin/python -m enterprise.server
```

開啟 [文件中心](http://127.0.0.1:8095)，在空白文件庫建立管理員，再到「組織與權限」建立部門與成員。帳號維護及其他角色見[身分設定](docs/production.md#帳密與-jwt)。文件、討論、簽核、稽核及流程設計都在同一個入口。另有[離線鑑識工具](docs/investigation.md)，僅供匯入既有事件資料時使用。

| 使用情境 | 設定 | 資料位置 |
| --- | --- | --- |
| 快速演練 | `--demo` 允許切換五個測試身分，僅限合成資料 | `data/demo.sqlite3` |
| 帳密與 JWT | 由管理者先建立帳號。登入後可在頁首修改密碼或登出 | `data/documents.sqlite3` |
| PostgreSQL | 帳密模式設定 `TRACECASE_DATABASE_URL`，使用 `postgresql+psycopg://` 連線字串與專用空資料庫 | 指定的資料庫 |
| 本機模型 | 啟動文件中心時附加 `--model qwen3:4b-instruct`，需已安裝該模型並啟動 Ollama | 原生模式使用 `127.0.0.1:11434`，Docker Desktop 經 `host.docker.internal` 連接同機服務 |
| 事件重建 | `python -m tracecase`，可用 `--db` 指定案件庫 | `data/tracecase.sqlite3` |

> 演練模式無身分驗證。桌面選單提供五種帳號範本。兩者均為本機開發用途，請勿開放到公網或使用真實機密文件。每個文件庫限一個 HTTP 閘道程序，可另設背景工作節點。

## 防護策略與文件關聯圖

1. 員工上傳含有「晨星計畫」的合成會議紀錄。資安分析師在「防護策略」輸入機密詞，試算同一段文字，確認命中後送審。
2. 稽核覆核人比較生效版與提案，確認影響範圍後核准。每次生效都會清除全庫內文索引、撤銷待審和未使用的下載核准。請先在獨立資料庫驗收。
3. 分析師選取該文件並重新檢測。命中機密詞時分為 L5，隔離阻止新交付。開啟「文件關聯圖」點選隔離單，核對操作者、事件和 SHA-256。
4. 「帳號風險與服務」顯示拒絕、交付與異常分數。資料不足時顯示規則基線。高分不會自動停權。

![分析師試算機密詞與提交防護策略](docs/assets/policy.png)

![複檢產生的隔離事件與文件版本關聯](docs/assets/relations.png)

## 資安防護中心

[技術架構、資料表與處置流程](docs/security.md) · [防護 API](docs/api.md#資安防護與隔離) · [資安驗收數據](docs/performance/README.md#資安防護驗收)

以 **SOC-04** 進入「資安管理中心」，開啟「資安防護中心」，依請求編號查詢輸入、檢索、模型額度及輸出判定。遇到異常交付時，選擇當前版本並按「隔離並撤權」。以 **AUD-01** 核對持有人、版本、檔案摘要及來源，再決定是否解封。解封後需重新申請授權。

![資安防護中心的隔離狀態及請求判定](docs/assets/security.png)

```mermaid
flowchart TB
  U["員工上傳、查詢或編輯"] --> I["身分、角色與版本檢查"]
  I --> F["解析與 DLP"]
  I --> Q["輸入防護與執行限額"]
  I --> J["Langflow 參數與租約檢查"]
  F -->|憑證或解析失敗| X["拒絕發布"]
  F -->|達隔離門檻| H["隔離文件，撤銷未使用授權"]
  F -->|通過| V[("受管文件版本")]
  Q --> A["自有文件檢索、遮罩與選句"]
  A --> C["再查版本與索引，回傳引文"]
  J --> F
  S["分析師核對異常交付"] --> H
  H --> R{"獨立覆核與原檔核對"}
  R -->|通過| V
  R -->|失敗| H
  F & Q & J & H & R -.-> T[("請求判定與業務事件")]
  classDef protect fill:#e4f6ef,stroke:#14766a,color:#104e45
  classDef hold fill:#fff2d8,stroke:#b47722,color:#694000
  class I,Q,A,C,J protect
  class H,R hold
```

| 防護範圍 | 實作 | 驗收方式 |
| --- | --- | --- |
| 輸入與入庫 | Unicode 正規化、個資遮罩、憑證拒絕與可疑指令隔離 | 核對拒絕回應、隔離單與模型呼叫次數 |
| 文件與模型 | 先遮罩再向量化，限制模型只能選句，回傳前重查授權與來源 | 推論期間隔離文件，確認沒有交付引文 |
| 隔離與撤權 | 同筆 SQL 交易清除分享與索引，撤銷未用核准並取消編輯 | 測試舊授權重用、執行中任務及同時解封 |
| 稽核與復原 | 以請求編號查看防護步驟，追溯文件版本與隔離單 | 在空白 PostgreSQL 與 MinIO 目標核對隔離狀態 |

## 差旅規範改版

員工收到一份差旅費核銷規範。財務部改名後，他要找出舊規定、送主管確認替換內容，並保留舊版交付紀錄。以下步驟可在演練庫重現。

1. 以 **FIN-17** 上傳 UTF-8 文字檔，內文為「差旅交通費核銷需附發票。主管審核後交財務部。」在「資料夾與回收桶」勾選文件並移至 `財務/差旅`。
2. 在文件右側展開「文件標籤與編輯」建立詞組或語意索引。開啟「文件問答」輸入「差旅核銷要附什麼？」核對「發票」所在的文件、版本與段落。
3. 在「流程設計中心 → 快速編輯」把「去除首尾空白」拖到文字替換之前，設定「財務部」改為「會計部」，再拖入「追加一行」填入「內部文件」。設定 L2 以上送主管覆核，其餘停止。命名並儲存流程，選取文件按「試算」，核對變更後按「立即執行」。
4. 切換為 **MGR-02**，在「部門簽核與政策 → 編輯覆核」核對版本與替換內容，再按「同意編輯」。也可委派同單位 **FIN-18** 覆核，期限 1–168 小時。申請者不能自批。
5. 回到 **FIN-17**，在「流程設計中心 → 快速編輯 → 我的排程」查看結果。完成後重新整理，在「資料夾與回收桶」比較上一版。若要查詢新內容，請為新版重建索引。

![差旅規範流程畫布，命中條件後等待主管覆核](docs/assets/flows.png)

### 文件生命週期

```mermaid
flowchart LR
  A["持有文件 v1"] --> B{"批次操作"}
  B -->|移動| C["更新邏輯資料夾"]
  B -->|鎖定| D["禁止升版與移動"]
  D -->|解鎖| A
  B -->|回收| E["撤銷授權、索引與待辦"]
  E --> T[("回收桶")]
  T -->|還原| A
  A -->|升版| V["v2 重新檢測"]
  V --> H["雜湊與差異行號"]
  classDef stop fill:#fff1e4,stroke:#b77724,color:#703f0e
  classDef verified fill:#e1f6ee,stroke:#168074,color:#125249
  class D,E stop
  class V,H verified
```

一次最多處理 50 份自有文件。伺服器依文件編號順序取鎖，任一項失敗就回滾整批。回收保留內容與歷史事件，不會復活舊的授權。比較可查看兩版摘要、大小與分級。256 KiB 以內的 TXT、CSV 另列對應行號，最多顯示 100 行。

### 引用如何產生

```mermaid
flowchart TB
  Q["問題或摘要要求"] --> A["本人目前版本的私人索引"]
  A --> B["詞組重疊與向量命中排序"]
  B --> C["讀取原檔並驗證 SHA-256"]
  C --> D["遮罩候選句，保留文件編號、版本與段落"]
  D --> M{"本機模型選句"}
  M -->|編號合法| V["回查版本與索引"]
  M -->|離線或格式錯誤| F["規則摘錄"] --> V
  V -->|仍有效| R["顯示有出處的原句"]
  V -->|已更動| X["中止並提示重新查詢"]
  classDef source fill:#eaf2ff,stroke:#477eb0,color:#153a63
  classDef verified fill:#e1f6ee,stroke:#168074,color:#125249
  class A,C,D source
  class V,R verified
```

問答最多取六份文件，每份選一個 900 字以內的索引段落，再抽取最多四個候選句。摘要必須指定文件。模型只能提供句子編號，伺服器從已核對的文字取回最多四句。無候選或模型未選句時回傳空清單。這是段落摘錄，可能漏掉其他段落的例外條款。遮罩僅涵蓋已定義的格式和連續長數字，不能保證去識別化。

## 文件查找與排程

在「我的文件」建立合成薪資範例，展開「文件標籤與編輯」輸入「企業月結」。試著查找「找出薪資 CSV 文件」，或改用「企業月結」。選擇文件後開啟「流程設計中心 → 快速編輯」，輸入原文字 `Demo`、替換成 `Finance`，儲存範本後指定執行時間，或留空立即排入。從「流程設計中心 → 快速編輯 → 我的排程」查看進度。完成後重新整理，核對新的版本與雜湊。

![文字替換與週期排程歷程](docs/assets/catalog.png)

### 本機模型查找

```mermaid
flowchart TB
  U["員工查找文件"] --> Q{"使用本機模型？"}
  Q -->|是| L["Ollama<br/>問題轉結構化條件"]
  Q -->|否| R["關鍵字與同義詞"]
  L --> V{"結構與列舉合法？"}
  V -->|否或離線| R
  V -->|是| D["讀取目前授權目錄"]
  R --> D
  D --> F["比對檔名、標籤<br/>等級、格式與檢測欄位"]
  F --> H["呈現命中文件與條件"]
  H --> P["獨立驗權<br/>遮罩預覽或下載申請"]
  classDef local fill:#e0f4ef,stroke:#137d70,color:#0d5047
  classDef model fill:#fff1d9,stroke:#b87922,color:#6a410d
  class L,V model
  class D,F,H,P local
```

模型只接收使用者問題及條件定義。服務在推論後才讀取可見目錄，支援薪資、個資、財務、合約與自訂關鍵字。授權目錄模式依文件中繼資料及檢測標記搜尋。輸入內容由本機 Ollama 處理，請勿在問題或標籤中輸入敏感值。關閉模型時仍可使用規則查找。

### 私人內文索引

在文件擁有者的「文件標籤與編輯」選擇「建立詞組索引」。回到搜尋列，切換至「我的內文」並輸入文件內出現過的中英文詞組。若要用近義表達查找，請先在本機 Ollama 安裝 BGE-M3，再改用以下啟動方式。

```sh
.venv/bin/python -m enterprise.server --demo --model qwen3:4b-instruct --embedding bge-m3:latest
```

對合成文件建立語意索引後，切換至「語意查找」。例如內文含「業務部差旅交通費核銷與住宿報帳」，可以查詢「員工出差旅費報銷」。結果標註命中段號和餘弦相似度。這個數值用於排序，無法判定文件中的陳述是否屬實。

```mermaid
flowchart TB
  A["擁有者選定文件版本"] --> B["核對雜湊並取出文字"]
  B --> M["正規化、檢查來源與遮罩"] --> C["每段最多 900 字，重疊 100 字"]
  C --> D["中文雙字與英文單詞摘要"]
  C -->|選用語意索引| E["本機 Ollama 嵌入模型"]
  D & E --> F{"版本仍一致？"}
  F -->|是| G[("段落詞組摘要與向量")]
  F -->|否| H["捨棄結果"]
  Q["查找問題"] --> I["詞組比對或向量排序"]
  G -->|本人且為最新版| I
  I --> R["每份取最高分段落，至多 30 份"]
  V["升版或手動移除"] -->|清除| G
  classDef good fill:#dcf5ed,stroke:#087369,color:#12473f
  class G,I,R good
```

[檢索程式](enterprise/retrieval.py) 只對主動建立索引的文件運作。支援上傳時可解析的格式，文字最多 48,000 字，超限拒絕建立。詞組模式要求同一段落包含全部查詢詞，未驗證詞序。語意模式的最低相似度為 0.35，使用相同模型及向量維度比較。目前採線性比對，適合小型目錄。嵌入模型接收經規則遮罩的段落與查詢，僅連至本機。詞組摘要和向量仍屬敏感衍生資料。共享資格不開放內文搜尋，升版後必須為新版重新建立索引。

### Langflow 編輯執行

```mermaid
sequenceDiagram
  autonumber
  actor U as 文件擁有者
  participant G as FastAPI
  participant D as SQL 任務表
  participant W as 排程執行緒
  participant F as Langflow lfx
  U->>G: 已儲存流程、文件版本與執行時間
  G->>D: 鎖定文件並驗權<br/>檢查重複排程
  G-->>U: 狀態與任務 ID
  W->>D: 依到期時間領取 queued 任務
  D-->>W: running 與綁定版本
  W->>W: 再驗身分、版本、內容摘要
  W->>F: Text Input<br/>1–8 個 Text Operations<br/>Text Output
  F-->>W: 有序模組的執行結果
  W->>W: 核對輸出並執行內容檢測
  alt 版本仍相符且檢測通過
    W->>D: 提交新版與失效紀錄<br/>標記 completed
  else 升版衝突、解析失敗或逾時
    W->>D: 保留既有版本並標記 failed
  end
  U->>G: 查詢排程與結果
```

[流程設計中心的快速編輯](enterprise/static/flows.mjs)按儲存的順序建立 Langflow `lfx.Graph`。可從文字替換、去除首尾空白、追加一行、轉成大寫、轉成小寫選 1–8 步，允許重複使用。拖曳把手或點箭頭改變執行順序。文件來源與發布檢查固定，不能拖除。試算只回傳分流、各步是否改變內容與最終大小。可立即送件或指定最遠 90 天內的單次排程。

支援 256 KiB 以內的 UTF-8 TXT、CSV，按字面替換所有符合文字，包含 CSV 欄名。請先用合成檔案確認替換範圍。在「快速編輯」只保留一個文字替換步驟，就能選每日或每週執行。每版依分級重新判斷是否送審。待執行時可取消，執行中的任務在服務重啟後標記失敗，已到期的待執行任務會繼續處理。替換參數在排隊期間保存在資料庫，進入終態即清除。若 lfx 安裝於另一個 Python 環境，請設定 `TRACECASE_LFX_PYTHON` 的絕對路徑。

**週期更新範例**　將文件中的唯一標記「日期待填」替換為「更新日 `{{date}}`」，選每週一次，共三次。每次依預定日套用台北日期，後續尋找上次寫入的完整文字。可設定 2–52 次，排程僅在前一次發布成功時才會建立下一次。遇到版本衝突、標記不唯一或檢測失敗就停止。服務離線時錯過多個日期，只執行一筆到期工作，再排至下一個未來時段。取消待執行項目即可終止整個系列。

```mermaid
stateDiagram-v2
  [*] --> queued
  queued --> cancelled: 手動取消
  queued --> running: 到期且成功領取
  running --> failed: 衝突、輸出異常或重啟
  running --> completed: 新版與任務同一交易提交
  completed --> queued: 尚有次數，建立下一筆
  completed --> [*]: 已完成全部次數
  failed --> [*]
  cancelled --> [*]
```

### 技術架構與程式位置

| 層級 | 技術 | 在專案中的用途 | 實作 |
| --- | --- | --- | --- |
| 文件管理介面 | HTML、CSS、ES Modules、Fetch | 登入、上傳、分享、簽核、目錄查找與編輯排程 | [app.mjs](enterprise/static/app.mjs) · [catalog.mjs](enterprise/static/catalog.mjs) |
| 文件預覽 | LibreOffice、PDFium、Tesseract、Pillow、HTML Dialog | 隔離轉檔、單頁重編碼、文字遮罩、翻頁與縮放 | [轉檔服務](ops/office_preview.py) · [讀取與驗證](enterprise/reader.py) · [預覽介面](enterprise/static/preview.mjs) |
| 調查介面 | SVG、Pointer Events | 拖曳、縮放、選節點回查引用。文件中心的案件調查採固定流程，鑑識工作台支援自訂分支 | [operations.mjs](enterprise/static/operations.mjs) · [canvas.mjs](web/canvas.mjs) |
| HTTP 入口 | Python 3.11、FastAPI、Pydantic、Uvicorn | DTO 驗證、Host 與 Origin 檢查、角色限制、傳輸位元組記錄 | [server.py](enterprise/server.py) |
| 認證 | scrypt、PyJWT、EdDSA、HttpOnly Cookie | 驗簽與撤銷檢查，依帳號取得角色及單位。外部目錄可選 RS256 與 JWKS | [passwords.py](enterprise/passwords.py) · [identity.py](enterprise/identity.py) |
| 文件交易 | SQLAlchemy Core、SQLite 或 PostgreSQL、psycopg | 版本鎖、簽核、授權撤回、事件寫入、告警判定及重啟對帳 | [ledger.py](enterprise/ledger.py) |
| 原檔保管 | Boto3、S3 相容 MinIO、SHA-256 | 隨機物件鍵、後端取件、交付前驗長度與摘要。預設使用資料庫 BLOB | [storage.py](enterprise/storage.py) |
| 內容處理 | openpyxl、pypdfium2、Pillow、Tesseract、正規表示式 | 子程序解析試算表、PDF 與文字，命中統計、分級及遮罩 | [inspection.py](engine/inspection.py) |
| 模型與目錄 | HTTPX、Ollama、JSON Schema | 問題轉目錄條件、事件查詢草稿與補查問題。由程式計數、校驗及判斷降級 | [catalog.py](enterprise/catalog.py) · [query.py](enterprise/query.py) · [assistant.py](enterprise/assistant.py) |
| 流程編排 | React Flow、Zustand、TypeScript、Pydantic、NetworkX | 圖形編輯、拓撲分層、分支合併、跨角色會簽及證據 | [畫布](studio/) · [執行服務](enterprise/workflows.py) |
| 排程 | SQL 任務表、Python Thread、Langflow lfx | 本機模式由單一執行緒領取任務，以獨立程序執行圖，逾時 60 秒，禁止使用者上傳可執行圖 | [jobs.py](enterprise/jobs.py) · [flow_worker.py](enterprise/flow_worker.py) |
| 入庫防護 | ClamAV、libmagic、DLP、Aho-Corasick、detect-secrets | 格式、防毒、企業詞庫、個資 | [fileguard](engine/fileguard.py) · [dlp](engine/dlp.py) |
| 模型防護 | Presidio、中文 spaCy、PyTorch、Ollama | 主機端遮罩與分類器覆核 | [獨立模型程序](guard/service.py) · [判定規則](guard/fusion.py) |
| 政策管理 | Pydantic、SQLAlchemy | 試算、送審、回復、單次例外 | [governance](enterprise/governance.py) |
| 行為分析與圖譜 | scikit-learn、ES Modules | Isolation Forest、自編碼器與事件追查 | [analytics](enterprise/analytics.py) · [操作頁](enterprise/static/governance.mjs) |
| 分層防護與隔離 | Python、ContextVar、SQLAlchemy、BoundedSemaphore | 輸入與來源檢查、限制模型用量、隔離、撤權及解封 | [screen.py](engine/screen.py) · [security.py](enterprise/security.py) · [工作台](enterprise/static/security.mjs) |
| 文件整理與畫布 | SQL 交易、SVG、Pointer Events | 批次移動、回收、鎖定、比對與條件範本 | [library.py](enterprise/library.py) · [toolbox.mjs](enterprise/static/toolbox.mjs) |
| 內文問答 | BGE-M3、詞組索引、Ollama | 版本限定、句子排序、來源回查 | [retrieval.py](enterprise/retrieval.py) · [answers.py](enterprise/answers.py) |
| 覆核與風險 | SQLAlchemy、DLP 等級與滑動時間窗 | 條件路由、代理、帳號統計 | [policies.py](enterprise/policies.py) |
| 分散式執行 | Redis、PostgreSQL | 排程補送、租約、逾時重試 | [worker.py](enterprise/worker.py) |
| 監控 | Prometheus、Grafana、OpenTelemetry | 延遲分布、工作狀態與 HTTP 追蹤 | [telemetry.py](enterprise/telemetry.py) · [部署設定](ops/) |
| 復原 | SQLite、PostgreSQL、S3 Object Lock | 聯合快照、保留與驗證還原 | [backup.py](enterprise/backup.py) · [archive.py](enterprise/archive.py) |
| 入庫與分區 | ASGI 串流、SHA-256、Ed25519、S3 | 隔離收件、分級政策、逐關驗簽、實體分流與分段驗證 | [intake.py](enterprise/intake.py) · [vault.py](enterprise/vault.py) · [storage.py](enterprise/storage.py) |
| 調查與簽章 | cryptography、Ed25519、排序 JSON | 封存事件、退回與結案、簽署及離線驗章 | [cases.py](enterprise/cases.py) · [seal.py](enterprise/seal.py) |
| 延伸鑑識 | Python、defusedxml、SQLite、graphlib | Windows XML、CSV、JSONL 正規化，流程拓撲排序與關聯圖 | [鑑識服務](tracecase/) · [欄位規格](docs/architecture.md) |
| 交付驗證 | Docker Compose、GitHub Actions、unittest、Playwright、HTTPX | 本機容器啟動、資料庫競爭測試、瀏覽器角色驗收、分階段施壓 | [Compose](compose.yaml) · [CI](.github/workflows/test.yml) · [負載工具](benchmarks/run.py) |

### 資安操作追蹤

```mermaid
flowchart TB
  H["HTTP 請求"] --> O{"本機來源、長度與路由檢查"}
  O -->|通過| A{"身分與角色"}
  O -->|入口拒絕| X["403 或 413"]
  A -->|拒絕| T["HTTP 稽核"]
  A -->|通過| B["檔案、申請、案件或排程"]
  B --> T
  B --> E["交易內業務事件"]
  E --> R{"觸發告警規則？"}
  R -->|是| Q["資安告警佇列"]
  T --> S["分析師篩選錯誤或拒絕"]
  Q & S --> I["調查與回查"]
  classDef event fill:#eaf2ff,stroke:#477eb0,color:#153a63
  classDef deny fill:#fce7e3,stroke:#b95843,color:#722d23
  class E,Q,T,S event
  class X deny
```

切到 SOC-04，從「資安管理中心」展開「操作稽核」，可查看最近 100 筆或只看狀態碼 ≥ 400 的請求。稽核只存時間、身分、方法、路由範本、數字目標、狀態和開始回應前的處理時間。排除憑證、問題、用途和文件內容。此表不包含入口層直接拒絕、靜態資源與公開設定。HTTP 200 不能取代傳輸結尾事件。背景排程的生命週期另寫入業務事件表。

## 操作演練

以下範例從空白演練庫開始。若已操作過編輯排程，可再上傳含 salary 欄位的 CSV，並依畫面上的實際版本、申請和事件編號追蹤。

| 步驟 | 身分 | 動作及觀察重點 |
| --- | --- | --- |
| 01 | FIN-17 | 空庫點選「建立合成薪資範例」，或自行上傳測試檔。輸入「月結對帳」送出申請。 |
| 02 | MGR-02 | 核對文件版本與用途，按「核准一次」。此時只有授權紀錄。 |
| 03 | FIN-17 | 按「下載一次」。第二次下載需重新申請。換成 FIN-18 可檢查文件隔離。 |
| 04 | FIN-17、MGR-02 | 再次申請並核准，下載前上傳同名新版。原申請變為「版本失效」。 |
| 05 | SOC-04 | 選第一筆申請，核對位元組數，點「研判補查方向」，再匯出 JSONL。 |
| 06 | SOC-04 | 在「告警與案件」選擇「版本失效」，立案並保存證據。輸入「哪些申請獲得核准？」產生草稿，確認「簽核與申請」後執行，點節點回查。 |
| 07 | SOC-04 | 填入「第二筆申請核准 v1，升版後失效，未見該次完成回應紀錄」，引用結果並送審。 |
| 08 | AUD-01 | 檢視送審引用，輸入覆核意見，結案並下載簽章報告。退回時可切回 SOC-04 補件。 |
| 09 | 調查人員 | 在選配的離線鑑識工具新增案件、匯入 JSONL、篩選「閘道」，點事件核對代碼及紀錄編號，加入筆記後匯出 HTML。 |

<details>
<summary>如何判讀這次交付？</summary>

應用程式送出回應後，會記下交給 ASGI 伺服器的位元組數。這項紀錄不能證實用戶端已落盤、帳號本人已閱讀或第三方已收件。收到中斷例外時記為 interrupted，服務重啟時缺少結尾的傳輸記為 unknown。未被觀察到的網路斷線仍可能留下完成紀錄。

</details>

## 告警與覆核

![從版本失效告警進入案件，透過畫布查核簽核、傳輸與採用的證據](docs/assets/investigation.png)

### 文件檢測與存取範圍

`FIN-17` 可選取 `FIN-18` 並按「分享」。同事依分級政策取得當版的遮罩閱讀、討論與申請資格。換版需重新開放。撤回時，待簽與已核准但未使用的申請一起失效。已開始送出的位元組無法收回。

```mermaid
flowchart TB
  F["串流送檢 · 核對個人政策"] --> X{"格式解析"}
  X -->|大檔或其他格式| Y["隔離 · 獨立查核"]
  X --> T["文字、試算表<br/>PDF 文字層"]
  X --> O["無文字層的 PDF 頁面<br/>Tesseract 繁中與英文 OCR"]
  T & O --> D{"檢測成功且<br/>無憑證標記？"}
  D -->|否| R["拒絕發布"]
  D -->|是| I{"疑似提示指令？"}
  I -->|是| Q["攔截並留收據"]
  I -->|否| C{"分級政策"}
  C -->|安全且可自動放行| V["版本與 SHA-256"]
  C -->|需簽核| Y
  Y -->|核准並重驗| V
  V --> P["遮罩預覽<br/>身分與時間浮水印"]
  V --> A["擁有者或指定員工"]
  A --> M["主管核准一次"] --> H["驗權與雜湊核對"] --> B["閘道分段回應"]
  P & B --> E[("事件紀錄")]
  classDef ok fill:#e0f6ee,stroke:#148679,color:#105447
  classDef warn fill:#fff0d4,stroke:#c38731,color:#744119
  class P,V,H,E ok
  class R,D warn
```

| 檢測結果 | 判讀 | 交付時 |
| --- | --- | --- |
| L1 | 已設定公開前綴且未命中其他規則 | 仍需簽核 |
| L2 | 一般內部文件 | 仍需簽核 |
| L3 | 命中電子郵件或台灣手機格式 | 產生敏感文件告警 |
| L4 | 命中身分證、薪資、信用卡、醫療識別碼或進階個資規則 | 產生敏感文件告警 |
| L5 極機密 | 主動指定時由主管及獨立稽核依序盲審 | 限本人申請單次取回，關閉分享、預覽與索引 |
| 安全攔截 | 疑似提示指令、機密詞或檢測達隔離門檻 | 留收據，無法用人工核准覆寫 |
| 拒絕發布 | 私鑰或憑證格式、解析錯誤、空白內容或逾時 | 不建立版本 |

[檢測器](engine/inspection.py) 可自動處理 8 MiB 內的 UTF-8 TXT、CSV、Markdown、DOCX 段落、XLSX 儲存格和最多 25 頁的 PDF。無文字的 PDF 頁面需要 Tesseract，容器版含繁中與英文。主機版設定 TRACECASE_OCR_ZH=1 可啟用已安裝的繁中語言包。混合頁面在入庫時讀取文字層，預覽版面時另檢測頁面 OCR。桌面版附帶隔離的 Office 轉檔服務，版面預覽與原檔下載分別授權。另有結構預覽取前六行，每行最多八欄，僅保留白名單內的欄名，其餘一律遮罩。舊版未檢測文件可重新上傳建立新版本。格式比對可能漏判，也不代表文件沒有惡意內容。

### 調查與簽章

拒絕兌換、核准失效、傳輸中斷、缺少結尾及敏感文件完成回應都會產生告警。同帳號十分鐘內預設完成三次回應時，最新一筆改以頻率規則告警，保留三次事件編號。佇列每 15 秒更新。策略可調整門檻。告警供分析師查證。

```mermaid
flowchart TB
  E["事件與告警同一交易提交"] --> S["分析師立案<br/>固定事件、檢測版本與文件摘要"]
  S --> Q["輸入問題或手選篩選條件"]
  Q -.-> L["本機模型選擇事件類別"]
  L -.-> C["人工確認類別與帳號"]
  Q --> C --> F["查詢快照並重算事件引用"]
  F --> N["分析師附調查意見送審"]
  N --> A{"稽核覆核"}
  A -->|退回並說明原因| Q
  A -->|結案| J["下載 Ed25519 簽章 JSON"]
  J --> V["以另行保管的公鑰離線驗證"]
  classDef act fill:#eaf2ff,stroke:#477eb0,color:#153a63
  classDef sign fill:#dcf5ed,stroke:#087369,color:#12473f
  class C,N,A act
  class S,F,J,V sign
```

[調查查詢](enterprise/query.py) 只在當案快照內運算。模型只收到問題與五種事件類別，請勿在問題中輸入機密。模型離線時改用關鍵字。點選畫布節點可查閱中間結果，送審時由伺服器重算最後節點。立案後發生的事件仍可在交付紀錄查詢。

假設下載的報告是 `C8.json`，在儲存庫根目錄驗章。演練庫與帳密模式分別使用 `data/demo/signing.pub` 與 `data/gateway/signing.pub`。

```sh
.venv/bin/python -m enterprise.seal ~/Downloads/C8.json --public data/demo/signing.pub
```

簽章涵蓋文件摘要、事件快照、篩選條件、引用、調查及覆核歷程。服務每次狀態轉換都重新簽署。以可信管道事先保存公鑰。驗章只能確認內容與該服務簽署時一致，無法排除簽署前竄改、整份回滾或簽章主機遭入侵。

## 本機容器環境

需要 Docker Compose、OpenSSL 和可用的 8095 連接埠。啟動腳本將建置檔放入暫存目錄，避免非 ASCII 路徑影響 BuildKit。首次執行建立 `data/stack.env`。保留該檔與三個命名磁碟區。

```sh
./TraceCase.command start
./scripts/stack.sh exec gateway python -m enterprise.desktop login
./scripts/stack.sh cp gateway:/srv/data/gateway/signing.pub "$PWD/data/container.pub"
./scripts/stack.sh down
```

啟動後開啟 [文件中心 · 8095](http://127.0.0.1:8095)，使用第二行設定的帳號及密碼登入。最後一行於使用完畢後執行。此配置使用 PostgreSQL 16 和 MinIO，預設只有閘道對本機發布連接埠。物件寫入後若資料庫提交失敗，可能留下未被引用的物件。測試環境共用 MinIO 管理憑證，正式部署應配置專用儲存權限及獨立金鑰管理。

### 企業權杖接入

在主機的非演練模式設定 `TRACECASE_DIRECTORY` 指向 [身分映射範例](examples/directory.json) 的本機副本，填入企業實際的 issuer、API audience、JWKS HTTPS 位址及 subject。此模式與帳密登入互斥，接受已核發的 RS256 Bearer 權杖。帳號、單位和角色由伺服器端映射，更新 accounts 時以原子替換方式寫回目錄。下一次驗證或工作執行會重新讀取、撤銷舊工作階段並清理受影響的授權、代理與待辦。帳號與 issuer、subject 固定綁定。更動其他設定須重啟。員工分享與主管簽核限同單位，分析與覆核角色具全組織範圍。可另啟用下方瀏覽器登入。

### 瀏覽器企業登入

以 [OIDC 設定範例](examples/oidc.json) 建立本機設定檔。向身分服務登記相同的回呼網址，設定授權端點、權杖端點、金鑰來源與已配發的 subject。瀏覽器 client ID 必須與 API audience 不同。公開用戶端使用 PKCE，若服務要求用戶端密碼，另以 `TRACECASE_OIDC_SECRET` 設定 HTTP Basic 驗證。請勿提交實際的身分映射與密碼。

```sh
TRACECASE_DIRECTORY="$PWD/data/oidc.json" .venv/bin/python -m enterprise.server
```

```mermaid
sequenceDiagram
  actor U as 使用者
  participant G as TraceCase
  participant I as 企業身分服務
  U->>G: 選擇企業登入
  G->>G: 暫存 state、nonce 與 verifier
  G-->>U: 303，附 S256 challenge
  U->>I: 登入並授權
  I-->>U: 重新導向，附 code 與 state
  U->>G: 回呼及一次性 Cookie
  G->>I: 比對 state 後以 code 和 verifier 換票
  I-->>G: ID Token
  G->>G: 驗簽、期限、nonce、受眾與帳號映射
  G-->>U: HttpOnly 工作階段
  U->>G: 登出
  G->>G: 銷毀本機工作階段
```

[登入模組](enterprise/sso.py) 適用於已登記的本機回呼。登入嘗試有效五分鐘，工作階段最長一小時且不超過 ID Token 期限，重啟即失效。登出只清除平台工作階段。已用本機 Dex 的 TLS 端點驗證登入、拒絕重放與撤權，正式接入前需另驗證企業租戶、HTTPS 反向代理及撤權策略。協定依據為 [OpenID Connect Core](https://openid.net/specs/openid-connect-core-1_0.html#IDTokenValidation) 與 [RFC 9700](https://www.rfc-editor.org/rfc/rfc9700.html#section-2.1.1)。

### SQLite 備份與復原演練

[備份工具](enterprise/backup.py) 適用於原檔保存在 SQLite 的文件中心。快照含文件及稽核紀錄，未加密，應存放於受保護的儲存空間。私鑰另行保管。以下使用演練庫，輸出目錄和復原檔不得已存在。

```sh
.venv/bin/python -m enterprise.backup backup data/demo.sqlite3 data/drill --key data/demo/signing.key
.venv/bin/python -m enterprise.backup restore data/drill data/restored.sqlite3 --key data/demo/signing.pub
```

```mermaid
flowchart TB
  S[("SQLite 線上資料庫")] --> B["一致性快照"]
  B --> C["完整性、各版摘要、案件驗章"]
  C --> D["簽署清單與快照分開保存"]
  D --> V{"可信公鑰驗章及內容驗證"}
  V -->|未通過| X["停止復原"]
  V -->|通過| R["清除分享、撤銷未用授權<br/>停用待執行任務"]
  R --> T[("新的復原檔案")]
  classDef good fill:#dcf5ed,stroke:#087369,color:#12473f
  class C,V,T good
```

復原會將中途傳輸標為未知，保留已結案報告，並停用可能重複執行的任務。復原檔需另外驗收，工具不會切換線上服務。對有外部物件鍵的資料庫，工具拒絕簽發完整快照。外部物件請改用下方聯合復原流程。

## 工作節點與復原

### 條件流程與排程

```mermaid
flowchart TB
  U["流程畫布<br/>選擇自有文件版本"] --> C{"DLP 等級條件"}
  C -->|停止| X["拒絕建立任務"]
  C -->|覆核| H["主管或有效代理人"]
  H -->|退回| Z["取消"]
  H -->|同意| J[("PostgreSQL 任務表")]
  C -->|直接執行| J
  J -->|到期任務 ID| R[("Redis 有序集合")]
  R --> W1["Worker 1"]
  R --> W2["Worker 2"]
  W1 & W2 --> L["交易領取與租約識別碼"]
  L --> E["Langflow lfx 獨立程序"]
  E --> P{"權限、版本、輸出與租約有效？"}
  P -->|是| N["新版本與完成事件一起提交"]
  P -->|否| F["保留原版"]
  L -.->|租約逾時或暫時錯誤| J
  classDef state fill:#eaf2ff,stroke:#477eb0,color:#153a63
  classDef human fill:#fff1e4,stroke:#b77724,color:#703f0e
  class J,R,L state
  class H human
```

畫布儲存敏感等級、兩個分支與模組順序。調整後另存為新流程，原本已送審的任務保留當時的參數。這是擁有者選用的單次範本，沒有取代管理者的全域權限檢查。一般編輯與週期更新使用獨立排程表單，不套用這個範本。請勿在範本輸入機密。

Compose 預設一個閘道、兩個背景工作節點。閘道每秒從 SQL 補送最多 500 筆到期編號，Redis 不保存內文。工作節點領取後以交易檢查狀態。執行逾 180 秒或遇到可重試的 503，分別以 2 秒、4 秒退避，最多嘗試三次。執行可能重複，只有當前租約可發布。未設定 `TRACECASE_REDIS` 時由閘道內的單一執行緒處理，重啟時中斷任務標為失敗。

### 帳號風險與監控

切換為 **SOC-04** 開啟「帳號風險與服務」。每位帳號的基準為前七天成功交付次數除以七。近 24 小時每次拒絕兌換加 15 分，交付次數超過「兩次」與「基準兩倍」中的較大值時，超量每次加 10 分，總分上限 100。頁面列出近期最多十筆事件編號，供調查排序使用，不會自動停權。帳密模式由平台管理員維護部門與停權狀態。外部登入則由企業目錄管理。

```mermaid
flowchart LR
  G["FastAPI"] -->|業務事件| DB[("SQL")]
  DB --> B["八日行為統計"] --> S["SOC 工作區"]
  G -->|路由延遲、狀態碼| M["受金鑰保護的 /metrics"]
  M --> P["Prometheus"] --> D["Grafana"]
  G -.->|OTLP HTTP| O["OpenTelemetry Collector"]
  O --> T["摘要日誌"]
  DB -->|任務統計| M
  classDef observe fill:#edeafb,stroke:#7060a2,color:#372369
  class P,D,O,T observe
```

```sh
export TRACECASE_OTLP=http://collector:4318/v1/traces
./scripts/stack.sh --profile monitor up --build --wait
# 完成檢查後停止服務並保留資料卷
./scripts/stack.sh --profile monitor down
```

[Prometheus](http://127.0.0.1:9095/targets) 顯示採集目標。[Grafana](http://127.0.0.1:3095/d/tracecase-gateway) 使用 admin 與 `data/stack.env` 內的 `DASHBOARD_SECRET`，提供流量、P95、任務及採集狀態。Collector 只寫入追蹤摘要。健康查詢檢查 SQL 與佇列連線，不保證每個節點、儲存服務和模型皆可用。

### PostgreSQL 與物件儲存聯合復原

```mermaid
sequenceDiagram
  participant P as PostgreSQL
  participant S as 原始物件桶
  participant A as 封存工具
  participant V as 獨立備份桶
  participant R as 空白資料庫與新桶
  A->>P: 開啟唯讀一致性交易
  P-->>A: 逐表輸出與版本指標
  A->>S: 讀取所有被引用物件
  S-->>A: 原檔位元組
  A->>A: 核對長度、雜湊與案件簽章
  A->>V: 快照、簽章清單和保留收據
  V-->>A: 取回指定快照
  A->>A: 驗章並撤銷舊授權與排程
  A->>R: 寫入新物件並回讀，更新指標和流水號
```

[封存與復原操作手冊](docs/recovery.md) 說明四個命令、所需權限和驗收步驟。備份桶需啟用 Object Lock。範例保留期為 30 天，使用 Governance 模式。測試使用同一主機的不同資料庫與儲存桶，未驗證跨區搬移或整台主機失效。

## 系統架構

### 01　執行邊界與資料流

兩個工作區分開存放資料。分析師手動選擇要交接的申請，鑑識工作台不直接查詢文件庫。虛線代表選配的本機模型。

```mermaid
flowchart TB
  subgraph UI["使用者入口"]
    U["員工 · 文件與申請"]
    M["主管 · 簽核"]
    A["分析師 · 事件核對"]
    R["稽核 · 覆核結案"]
  end
  subgraph GW["文件中心 · 8095"]
    API["FastAPI · 角色與擁有者檢查"]
    TX["SQLAlchemy · 版本與授權交易"]
    DB[("SQLite 或 PostgreSQL")]
    REV["引用核對與補查建議"]
    API --> TX --> DB
    TX -->|選配| O[("MinIO 版本物件")]
    DB --> Q["告警與案件快照"]
    Q --> C["調查畫布與覆核"]
    C --> K["Ed25519 簽章報告"]
    API --> REV
    DB -->|事件| REV
  end
  U & M & A & R --> API
  REV -.->|事件編號與類型| L["本機 Ollama"]
  API -->|選定申請| J[/"JSONL"/]
  subgraph IR["選配 · 離線鑑識工具"]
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
  class U,M,A,R,H blue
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

完整端點、參數、錯誤處理及 curl 範例見 [API 開發手冊](docs/api.md)。

每個文件版本以文件 ID 和版號定位。預設將原檔保存在資料庫，設定物件儲存後改存物件鍵與摘要。下圖表示邏輯關聯，版本與申請的對應由服務交易檢查。

```mermaid
erDiagram
  DOCUMENT ||--|{ VERSION : contains
  DOCUMENT ||--o{ REQUEST : receives
  DOCUMENT ||--|{ EVENT : records
  REQUEST o|--|{ EVENT : traces
  DOCUMENT ||--o| TAGS : describes
  VERSION ||--o{ EDIT : schedules
  VERSION ||--o{ PASSAGE : indexes
  VERSION ||--o| INSPECTION : classifies
  VERSION ||--o| PREVIEW : masks
  VERSION ||--o{ GRANT : authorizes
  EVENT ||--o| ALERT : triggers
  ALERT ||--o| REVIEW : snapshots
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
| GET /api/workspace | 登入身分 | 員工只見自己或獲授權的文件，主管可看用途，分析師不回傳用途 |
| POST /api/documents | 員工 | 上傳原始位元組，以 name 指定檔名。升版帶 doc 與 base |
| POST /api/requests | 擁有者或獲授權員工 | 以 doc、version、purpose、nonce 建立申請 |
| POST /api/requests/{id}/decision | 主管 | approve 布林值，禁止自批 |
| POST /api/requests/{id}/transfer | 原申請人 | 單次回應或拒絕 |
| GET /api/requests/{id}/events | 分析師 | 該版發布、預覽、分享與本次申請歷程 |
| POST /api/requests/{id}/review | 分析師 | 核對後的補查方向、事件引用及處理模式 |
| POST /api/documents/{doc}/{version}/grant | 擁有者 | 開放或撤回指定員工的申請資格 |
| POST /api/documents/{doc}/{version}/preview | 獲授權員工 | 紀錄預覽事件，回傳遮罩欄位與浮水印 |
| GET /api/alerts | 分析師、覆核人 | 覆核人限已送審與已結案案件 |
| GET、POST /api/cases/{id} | 分析師、覆核人 | 查閱快照，依角色與修訂序號執行立案、送審、退回或結案 |
| POST /api/cases/{id}/plan | 分析師 | 將調查問題轉成篩選草稿 |
| POST /api/cases/{id}/query | 分析師、覆核人 | 回傳條件、事件編號及交付統計 |
| GET /api/cases/{id}/report | 分析師、覆核人 | 僅可匯出已結案且簽章有效的報告 |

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

模型從「核對端點」「核對簽核」「補查傳輸」三種任務擇一，附上最後事件。服務檢查引用與分類，只顯示該任務預先定義的補查問題。模型沒有文件存取權或執行操作的工具。CI 使用替身測試錯誤引用、錯誤分類與服務離線，實機推論另行驗證。

## 調查畫布

### 06　鑑識工作台 · 從證據到事件重建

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

[帳密與工作流程壓測](docs/performance/secure-acceptance.md)涵蓋 240 次合成請求，分開量測密碼驗證、JWT 工作區、流程試算及跨帳號拒絕。

macOS 可用 [TraceCase-Verify.command](TraceCase-Verify.command) 建立隔離的企業驗收環境。它預設以五個測試帳號驗證 JWT 登入，執行文件防護、授權交付、模型問答、Langflow 改版及政策複檢。執行前請依[環境需求和實測報告](docs/performance/secure-acceptance.md)配置本機模型。測試結束會關閉專用服務，保留檢查結果與品質警示。

[壓力測試數據報告](docs/performance/README.md) 涵蓋 P1–P23。P20 兩輪以 512 份與 4,096 份合成文件執行 9,160 次操作，均通過斷言。六個用戶端混合查詢的 P95 由 139.45 ms 上升至 637.33 ms。另一組容器驗收中，兩個節點中斷後完成八筆任務，四次聯合復原均通過回讀核對。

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
| 文件中心與授權交易 | 單組織、固定角色、單閘道，預設無單檔配額，仍受暫存空間、代理與掃描器限制。無法觀察繞過閘道的 NAS、郵件附件或端點副本 |
| 事件時間軸與雜湊核對 | 內建調查流程支援服務端簽章。獨立鑑識工作台以 JSONL 交換資料。物件保留僅適用備份。線上事件未整合外部時間戳或獨立金鑰託管 |
| 案件工作台 | 限本機，無多人登入。每案 10,000 筆事件，每流程 20 個節點 |
| 本機研判 | 支援補查問題與五類篩選草稿。沒有開放跨案查詢或任意 SQL |

### 08　正式環境延伸規劃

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


## 產生離線架構手冊與部署包

使用 Python 3.11、Node.js 22 和 Chrome。在乾淨的儲存庫根目錄執行，部署原始碼取自 HEAD。流程會渲染 README 與技術文件內的 Mermaid 圖，驗證技術手冊的桌面和手機寬度，再將手冊加入部署包。

```sh
npm ci --ignore-scripts
npm install --prefix dist/tools --ignore-scripts --no-audit --no-fund mermaid@11.17.2
python3 -m pip install Markdown==3.10.2
BROWSER_CHANNEL=chrome node scripts/architecture.cjs
python3 scripts/package_desktop.py --manual
```
