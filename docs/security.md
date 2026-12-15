# TraceCase 資安模組技術架構與操作流程

[平台總覽](../README.md) · [API 契約](api.md#資安防護與隔離) · [壓測資料](performance/README.md#資安防護驗收) · [復原手冊](recovery.md)

資安模組以**文件編號與版本**決定可執行的操作。以差旅規範為例，員工可以持有原檔、為當前版本建立私人索引、授權同事提出下載申請。三種權限分開檢查。若分析師發現交付異常，可先隔離該版，停止新的交付與編輯，再由覆核人核對來源和雜湊。

![資安防護中心的隔離清單、請求編號及防護判定](assets/security.png)

## 1　執行邊界與技術分工

```mermaid
flowchart TB
  U["員工與主管"] --> G
  A["資安分析師與獨立覆核人"] --> G
  subgraph gateway["單一 FastAPI 閘道"]
    G["Host、Origin、長度與欄位檢查"] --> I["身分驗證與角色、單位映射"]
    I --> V["文件持有人、版本、分享、隔離與任務狀態"]
    V --> F["入庫檢測"]
    V --> Q["查找與問答"]
    V --> J["編輯與交付"]
    V --> H["隔離與解封"]
    Q --> D["來源遮罩與輸出檢查"]
  end
  I -.-> ID["帳密 JWT 或 OIDC 與 JWKS"]
  F --> P["ClamAV、libmagic 與受限解析程序"]
  P --> DLP["DLP、機密詞與敏感憑證"]
  DLP & D -.-> GUARD["Presidio、分類器與本機 Judge"]
  D <-->|本機 HTTP| L["Ollama · BGE-M3 與 Qwen"]
  J --> W["SQL 任務與 Redis 編號佇列"]
  W --> E["Worker · 受限模組 Langflow 圖"]
  E --> F
  V & H & F --> DB[("SQLite 或 PostgreSQL")]
  F --> B[("版本原檔 · BLOB 或 S3")]
  G -.-> T["請求稽核與防護判定"]
  T --> DB
  classDef guard fill:#e4f6ef,stroke:#14766a,color:#104e45
  classDef boundary fill:#e8f0ff,stroke:#456faf,color:#183a73
  classDef review fill:#fff2d8,stroke:#b47722,color:#694000
  class I,V,F,D guard
  class DB,B,L,E boundary
  class H,T review
```

| 層次 | 程式與技術 | 檢查與失敗行為 |
| --- | --- | --- |
| HTTP 入口 | [server.py](../enterprise/server.py) · ASGI、FastAPI、Pydantic | 本機部署限回環 Host。企業模式核對 HTTPS 來源與 Host。容器另允許監控服務取得指標。POST 需 Content-Length，原檔按各層配額檢查，其他請求依路由限 4 至 128 KiB。欄位錯誤不回顯輸入值 |
| 帳密與 JWT | [passwords.py](../enterprise/passwords.py) · scrypt、EdDSA、PyJWT | 帳號驗證與密碼更新共用限流，每帳號每分鐘 6 次、閘道 120 次，最多同時驗證兩筆。檢查 jti 和帳號版本，停權撤銷相關分享、代理、申請與工作 |
| 外部目錄與分權 | [identity.py](../enterprise/identity.py)、[sso.py](../enterprise/sso.py) · OIDC、PKCE、PyJWT、RS256 | 登入與 API 使用不同 audience。比對 issuer、subject、單位與角色。目錄變動後撤銷受影響的取得權與工作，舊工作階段失效 |
| 文件檢測 | [inspection.py](../enterprise/inspection.py)、[screen.py](../enterprise/screen.py) · Python 子程序、openpyxl、PDFium、Tesseract | 解析後以 Unicode 正規化文字辨識個資、憑證與受限指令。原始位元組用於雜湊及儲存，不修改原檔 |
| 授權與隔離 | [ledger.py](../enterprise/ledger.py)、[security.py](../enterprise/security.py) · SQLAlchemy Core、資料列鎖 | 文件鎖保護狀態轉換。SQLite 用 BEGIN IMMEDIATE，PostgreSQL 先鎖文件再處理申請或任務。隔離中的新操作回 403 |
| 模型輸入與檢索 | [retrieval.py](../enterprise/retrieval.py)、[answers.py](../enterprise/answers.py) · HTTPX、詞組雜湊、向量內積 | 問題先檢查，來源先驗權並回讀驗證。規則遮罩先於切段與向量化。共享預覽資格不能用於內文問答 |
| 模型輸出 | [answers.py](../enterprise/answers.py)、[catalog.py](../enterprise/catalog.py)、[query.py](../enterprise/query.py) · JSON Schema、列舉、伺服器選句 | 模型只提出條件、事件分類或候選句編號。型別錯誤、越界或額外欄位不得成為引文。模型無下載、授權、SQL 或發布介面 |
| 流程執行 | [jobs.py](../enterprise/jobs.py)、[worker.py](../enterprise/worker.py)、[flow_worker.py](../enterprise/flow_worker.py) · Redis、Langflow lfx | 檢查替換參數、原始版本、任務租約及輸出。按順序執行 1–8 個核准類型的文字模組，拒絕自訂程式與外部連線節點。隔離時取消工作並清除租約 |
| 資源控制 | [security.py](../enterprise/security.py) · monotonic clock、deque、Lock、BoundedSemaphore | 每帳號滑動窗口加上閘道總並行上限。超過上限立即回 429，不排隊等待模型 |
| 稽核與調查 | [catalog.py](../enterprise/catalog.py)、[security.mjs](../enterprise/static/security.mjs)、[cases.py](../enterprise/cases.py) | 分開保存 HTTP 紀錄、防護步驟、業務事件和簽章案件。可按請求編號與結果查詢 |
| 維運與復原 | [telemetry.py](../enterprise/telemetry.py)、[archive.py](../enterprise/archive.py) · Prometheus、OpenTelemetry、Ed25519、S3 | 指標以路由樣板分組。復原保留隔離與防護紀錄，清除舊分享、代理和未完成的授權 |

## 2　判定與資料保存

防護規則版本為 `document-3.<生效策略編號>`，入庫掃描器版本為 `dlp-3`。在同一 HTTP 請求中，`ContextVar` 保存各步驟的結果。所有步驟依執行順序寫入 `steps`。單次請求最終標記取下表由上而下第一個有命中的結果。實際是否建立版本、能否交付，要一併檢查 HTTP 狀態與資源狀態。

| 優先順序 | 標記 | 範例 | 後續行為 |
| --- | --- | --- | --- |
| 1 | block · 已拒絕 | 查詢含受限指令、憑證格式、模型超額、存取隔離版本 | 中止該操作。輸入檢查未通過時不呼叫模型 |
| 2 | flag · 需關注 | 文件命中指令規則、分析師隔離、模型選句失敗 | 入庫可保留隔離版本。模型故障時依路徑改用規則。只有隔離單能代表文件已受管制 |
| 3 | sanitize · 已清理 | 正規化、移除格式控制字元、遮罩個資或長數字 | 使用處理後的文字繼續 |
| 4 | allow · 通過 | 原檔已檢測、來源可用、引用編號合法 | 仍須通過每個操作自己的授權檢查 |

```mermaid
flowchart LR
  R["請求進入閘道"] --> K["配置 X-Request-ID"]
  K --> G["收集判定步驟"]
  G --> B{"需要阻擋？"}
  B -->|是| X["停止該操作"]
  B -->|否| A["執行或使用規則結果"]
  A & X --> S["準備回應"]
  S --> H[("tc_http_log")]
  S --> D[("tc_guard_decisions")]
  D --> UI["資安防護中心"]
  A -.-> E[("tc_events")]
  E --> C["案件快照與簽章"]
  classDef danger fill:#fde9e5,stroke:#bd5a4c,color:#762a20
  class X danger
```

| 資料表 | 核心欄位與關聯 | 使用方式 |
| --- | --- | --- |
| `tc_intakes`、`tc_upload_rules`、`tc_vault_blocks`、`tc_conversation` | trail、rules、batch、part、doc、version | 入庫歷程、配額、分段及版本留言 |
| `tc_documents`、`tc_versions`、`tc_inspections` | doc、version、owner、digest、size、result、object_key | 確認檔案版本、內容摘要及掃描規則 |
| `tc_grants`、`tc_requests` | doc、version、recipient、owner、status、expires | 區分申請資格、主管核准與一次性實際兌換 |
| `tc_passages` | doc、version、part、terms、vector、model | 私人索引。遮罩與詞組雜湊仍可能保留敏感衍生資訊 |
| `tc_edits` | id、doc、version、actor、state、params | 連結待辦、執行租約與終止原因。流程範本和待執行替換內容屬受保護資料 |
| `tc_security_holds` | id、doc、version、actor、reason、at、reviewer、resolution、released | released 為空代表隔離中。解封更新原單，下一次隔離使用新編號 |
| `tc_guard_decisions` | request_id、at、policy、actor、route、status、action、steps | 儲存規則代號、步驟與必要的版本參照。省略原始問題、命中字串、回應正文和權杖 |
| `tc_http_log` | actor、route、target、status、ms | 最近路由操作與開始回應前耗時。此表沒有 request_id，不能單靠時間做唯一關聯 |
| `tc_events`、`tc_alerts`、`tc_reviews` | doc、version、ticket、kind、reason、envelope | 隔離事件的 reason 為隔離單號。部分交付事件產生告警，立案後保存簽章快照 |

業務狀態和對應事件在同一筆交易提交。HTTP 稽核及防護判定另外在開始送出回應時寫入。入口層直接拒絕的 Host、Origin 或長度錯誤不經此階段。一般請求未產生防護步驟時只寫 HTTP 稽核，經路由處理的 401、403、429 另留阻擋判定。防護紀錄未逐筆簽章，具資料庫管理權限者仍能變更內容。

## 3　文件入庫與資料外洩防護

```mermaid
flowchart TB
  U["上傳文件或發布新版"] --> V{"長度與副檔名符合？"}
  V -->|否| X["拒絕，未建立新版本"]
  V -->|是| AV{"已配置的 ClamAV 檢查通過？"}
  AV -->|拒絕或故障| X
  AV -->|通過或本機未配置| P["libmagic 驗型與子程序抽取文字"]
  P --> N["正規化與 DLP 分級"]
  N --> D{"解析失敗或命中憑證格式？"}
  D -->|是| X
  D -->|否| I{"達隔離等級？"}
  I -->|檢測命中| X
  I -->|指定等級須簽核| H["收據與 Q 區物件"]
  AV -->|其他格式或大檔| H
  I -->|自動編輯命中| X
  I -->|未命中| S["建立版本、摘要與遮罩預覽"]
  H --> R["人工查核或雙人盲審"]
  R -->|重驗通過| S
  S --> A["可申請下載或建立私人索引"]
  classDef danger fill:#fde9e5,stroke:#bd5a4c,color:#762a20
  classDef pending fill:#fff1d8,stroke:#c28325,color:#754813
  classDef ok fill:#e4f6ef,stroke:#14766a,color:#104e45
  class X danger
  class H,R pending
  class S,A ok
```

- **解析上限**　TXT、CSV、MD 採 UTF-8。DOCX 以 defusedxml 讀取 WordprocessingML 段落，含 .bin 即拒絕。XLSX 限 512 個壓縮項目、宣告解壓總量 16 MiB、走訪計數上限 150,000。PDF 最多 25 頁，沒有文字層時執行 OCR，容器與企業模式使用繁中及英文。外層子程序逾時 18 秒，Linux 另限虛擬記憶體 768 MiB。
- **分級**　使用已配置的公開檔名前綴且無其他命中為 L1，一般文件 L2，電話或信箱格式 L3，身分證與薪資、擴充個資或 Presidio 實體命中為 L4，機密詞或疑似提示指令為 L5。多項命中以較嚴格條件處置。預設 L5 隔離，可調至 L3、L4。L1 不提供匿名讀取。
- **拒絕**　檔名或可解析內文符合私鑰或指定憑證格式時回 422。空白、解析失敗或逾時亦拒絕。檔案解析只檢查可抽取的文字，未涵蓋加密容器、混合頁面的影像文字或所有隱藏內容。
- **入庫前隔離**　新上傳先放在非公開暫存區。命中提示指令或機密詞只留攔截收據，沒有正式版本。需人工判定的檔案存入 Q，通過最後一關才寫入對應等級。未解析內容禁止線上閱讀及問答。詳見[入庫與隔離](drive.md)。
- **入庫後暫停**　既有文件遭通報或複檢命中時使用 tc_security_holds，撤銷分享與未使用的授權。解除暫停不會降低保密等級。

## 4　私人索引與模型問答

```mermaid
sequenceDiagram
  autonumber
  actor U as 員工
  participant G as FastAPI
  participant S as 防護模組
  participant D as 版本庫與私人索引
  participant M as 本機模型
  U->>G: 提問或要求摘要
  G->>S: 正規化、憑證與受限指令檢查
  alt 不允許的輸入
    S-->>U: 403 與請求編號
  else 通過輸入檢查
    S->>S: 遮罩與模型額度檢查
    opt 語意查詢
      S->>M: 遮罩後的查詢
      M-->>G: 查詢向量
    end
    G->>D: 限本人、目前版本及已索引文件
    D-->>G: 候選段落編號
    G->>D: 核對隔離狀態、原檔大小與摘要
    G->>S: 重新檢查完整來源並遮罩
    S->>M: 問題與編號候選句
    M-->>G: JSON 句子編號
    G->>D: 再查版本、隔離狀態與索引
    alt 文件已變更或隔離
      G-->>U: 中止回應，無引文
    else 來源仍可使用
      G-->>U: 伺服器取回遮罩句子與來源
    end
  end
```

建立私人索引時，先讀取並驗證原檔。文字經 NFKC 正規化後，移除格式控制字元，檢查受限指令與憑證，再遮罩身分證、電話、信箱及連續四位以上數字。此步驟先於切段，可減少敏感值跨段時洩漏。每段最多 900 字，重疊 100 字。語意模式以每批最多八段送入本機嵌入模型。詞組模式僅建立雜湊詞組。

問答最多選六份文件，每份取一段，最多四句，每句最多 180 字。模型只能回傳 `citations` 整數陣列，最多四筆。伺服器拒絕額外欄位、布林值與越界編號，並去除重複項目。模型回傳空陣列時顯示證據不足。模型無回應或格式錯誤時，最多取前三句並標為規則摘錄。版本、索引、來源安全或雜湊檢查失敗時不得用規則繞過。

**更新舊資料庫**　新規則不會重寫既有原檔或重新計算舊向量。舊文件在問答取句時仍重新檢查。管理者應安排擁有者移除並重建舊索引，並另行檢查既有版本的分級。遮罩可能影響日期、金額與編號的搜尋，引用只供定位原文。

## 5　隔離、撤權與獨立解封

```mermaid
sequenceDiagram
  autonumber
  actor S as SOC 分析師
  participant G as 閘道
  participant D as SQL 資料庫
  participant B as 原檔儲存
  actor A as 稽核覆核人
  S->>G: 指定文件、版本與隔離原因
  G->>D: 取得文件鎖並核對當版
  rect rgb(232, 246, 242)
    G->>D: 建立隔離單、移除分享與索引
    G->>D: 撤銷待審與未兌換核准
    G->>D: 取消待覆核、排隊及執行中任務
    G->>D: 寫入事件並提交
  end
  G-->>S: 回傳隔離單號
  A->>G: 指定隔離單與核對結論
  G->>D: 確認角色分離、當版與尚未解封
  G->>B: 回讀原檔，核對大小與 SHA-256
  alt 無法讀取或摘要不同
    G-->>A: 409，維持隔離
  else 驗證通過
    G->>D: 條件更新隔離單、寫入解除事件
    G-->>A: 解除隔離，舊授權維持失效
  end
```

| 情境 | 具體處理 |
| --- | --- |
| 分析師已選取舊版本 | 文件已升版時回 409。重新核對當前版本再決定是否隔離 |
| 主管剛核准下載 | 尚未兌換則改為 invalidated。下載時再次核對隔離與授權 |
| 傳輸已取得原檔並進入 streaming | 繼續記錄完成或中斷，隔離無法收回已送出的位元組 |
| 模型正在選句 | 回傳前重新核對文件與索引。隔離會移除索引，即使很快解封也不會自動恢復 |
| Worker 已在執行 | 取消狀態與清空租約使舊工作無法提交。子程序可能仍執行到結束 |
| 四筆覆核請求同時送達 | 鎖定同一文件並檢查隔離單仍有效。測試中僅一次成功，其餘回 409 |
| 原檔完整但仍含疑似提示指令 | 解封僅開放一般文件操作。重建索引時再次拒絕可疑來源，須由持有人提交清理後的新版本 |
| 備份復原 | 保留隔離單與防護判定，驗證原檔不會自動解除隔離 |

## 6　角色與操作演練

| 操作 | 員工 | 主管 | 資安分析師 | 稽核覆核人 |
| --- | --- | --- | --- | --- |
| 私人內文索引及問答 | 僅本人當版 | 無 | 無 | 無 |
| 下載簽核 | 無 | 同單位且不得自批 | 無 | 無 |
| 編輯覆核 | 有效代理且不得自批 | 同單位 | 無 | 無 |
| 查詢防護步驟及請求編號 | 無 | 無 | 可查 | 不回傳判定明細 |
| 查詢隔離單、檔案摘要和解除紀錄 | 無 | 無 | 可查 | 可查 |
| 手動隔離 | 無 | 無 | 可執行 | 無 |
| 解除隔離 | 無 | 無 | 無 | 須與隔離人及文件持有人不同 |

1. 以 FIN-17 上傳僅含合成內容的 TXT，例如「差旅核銷需附收據。聯絡信箱 travel@example.org」。建立詞組索引後查詢「差旅核銷」。確認回應中不含完整信箱。
2. 切換 SOC-04，開啟「資安防護中心」，篩選「已清理」。展開該筆紀錄，核對文件編號、版本、規則及請求編號。若員工遇到拒絕，也可依畫面提供的完整編號查詢。
3. 選取這份測試文件，指定「異常交付」，確認「隔離並撤權」。切回 FIN-17，文件仍在清單中，原本的申請與編輯控制項已停用。
4. 以 AUD-01 開啟隔離清單，確認持有人、摘要與來源。只有經外部核對且確認可解除時，才選擇「已完成核對」或「規則誤判」。無法判斷時保留隔離。
5. 回到 FIN-17。重新建立索引、分享及下載申請。先前已核准的申請無法重用。

## 7　執行參數、驗收與限制

| 設定 | 預設 | 作用 |
| --- | --- | --- |
| `TRACECASE_MODEL_RPM` | 60 | 同帳號最近 60 秒內允許進入模型處理的請求數。有效範圍 1–10,000 |
| `TRACECASE_MODEL_PARALLEL` | 4 | 單閘道可同時處理的模型請求上限。有效範圍 1–64 |
| `--model` | 未設定 | 啟用本機對話模型。查找、選句及調查草稿仍有規則路徑 |
| `--embedding` | 未設定 | 啟用向量化及語意檢索。指定語意查找但無模型時回 503 |

用量按一次進入模型路徑的 API 請求計算。一次問答可能包含嵌入和選句，仍計一次。模型故障也會消耗已取得的額度。純詞組檢索不占模型槽位。計數保存在單一閘道記憶體，重啟後清零。Redis 僅傳遞排程編號，未提供跨閘道共享限流。

```sh
python -m unittest discover -s tests -p test_security.py
python -m benchmarks.protection
./scripts/verify-stack.sh
```

[測試程式](../tests/test_security.py) 涵蓋輸入短路、遮罩、資源上限、角色分離、競爭解封、原檔異常、問答及編輯進行中隔離。[瀏覽器驗收](../tests/security.cjs) 使用本機測試庫切換三個角色。[負載腳本](../benchmarks/protection.py) 使用臨時 SQLite，容器演練另需 Docker 及空閒的測試連接埠。

規則比對可能誤判規範範例，也可能漏掉未列出的內容。使用者仍需核對引用與文件來源。雜湊驗證只核對儲存時的內容一致性。ClamAV 須另行配置與維護病毒碼。平台未提供端點代理、企業全網流量攔截或跨區容錯。演練模式可自由切換角色，只限本機合成資料。

設計參考 [OWASP 提示注入風險說明](https://genai.owasp.org/llmrisk/llm01-prompt-injection/) 中的外部來源風險，以及 [OWASP Logging Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html#data-to-exclude) 對稽核敏感欄位的處理建議。

## 8　防護服務與策略管理

[管理 API](api.md#防護策略與證據圖譜) · [部署條件](production.md) · [兩輪模型實測](performance/security-release.md)

[ClamAV INSTREAM](https://docs.clamav.net/manual/Usage/ClamdProtocol.html) 透過本機 Unix socket 以 64 KiB 區塊傳送原檔，完整 clean 回覆才繼續，偵測命中回 422，無法取得有效回覆則回 503。接著以 file 讀取前 256 KiB，核對 MIME、PDF 或 ZIP 檔頭，再由格式解析器讀取內容。這些檢查不能排除所有惡意內容。

[規則 DLP](../enterprise/dlp.py) 使用台灣統編檢查碼、Luhn、健保卡上下文、MR 加八位數的病歷格式與地址規則。機密詞經正規化後以 Aho-Corasick 比對。detect-secrets 僅使用 AWS、GitHub 和 JWT 的離線字串偵測。高熵偵測需要憑證上下文，連線字串另行檢查。命中憑證或注入規則時不送模型。

[Presidio Analyzer](https://presidio.dataprivacystack.org/analyzer/) 以中文 spaCy 配合自訂辨識器處理姓名、證號、電話、統編、帳號和地址。偵測程序取得正規化原文和等長遮罩副本，回傳類別、位置、分數與判定。分類前將連續遮罩符號壓成「已遮罩」。輸入超過 48,000 字時拒絕深度檢測，避免只採前段內容。原檔保存在受限文件庫，檢測不會改寫取得授權後交付的原檔。

```mermaid
flowchart TB
  A["本機遮罩副本"] --> B["每個分類器採 512 token 窗口，重疊 64"]
  B --> C["分別取各模型最高風險分數"]
  C --> D{"最高分至少 0.30？"}
  D -->|否| L["通過注入檢查，仍須驗權"]
  D -->|是| T{"達策略門檻並有第二模型支持，或單模型達門檻？"}
  T -->|是| H["查詢阻擋或上傳隔離"]
  T -->|否| J["Judge 逐段覆核"]
  J -->|所有段落安全| L
  J -->|任一段落有風險| H
  J -->|服務故障或格式錯誤| X["503 停止處理"]
```

預設高風險門檻為 0.90。多模型模式要求第二高分至少 0.30，未達共識時由 Judge 覆核。Judge 每段最多 1,600 字、重疊 150 字。只接受單一布林欄位 block。選配分類器未配 Judge 時，灰區保守攔截。企業啟動要求中文分類器、Presidio 與 Judge。服務不提供授權或工具操作介面。

### 策略生效與單次例外

```mermaid
stateDiagram-v2
  [*] --> Proposed: 分析師提交生效版號和完整政策
  Proposed --> Rejected: 獨立駁回
  Proposed --> Approved: 獨立核准
  Approved --> Rescan: 舊索引和未用下載核准失效
  Rescan --> Held: 達隔離門檻
  Rescan --> Eligible: 通過檢查
  Held --> Eligible: 獨立解封
  Eligible --> Manager: 重新申請
  Manager --> Exception: 受限單位獲主管核准
  Manager --> Redeem: 一般單位獲主管核准
  Exception --> Redeem: 獨立覆核通過
  Exception --> Expired: 拒絕或逾期
  Redeem --> [*]: 兌換時重查版本與資格
```

只有一份提案可待審。PostgreSQL 以交易層 advisory lock 排序策略寫入，SQLite 使用 BEGIN IMMEDIATE。核准與失效作業在同一交易提交。舊版回復須另行提案。政策包含實際機密詞，應限制資料庫、備份與覆核介面權限。試算使用合成文字，判定紀錄省略試算原文。

受限單位的主管核准會建立單次例外。授權仍受原本 900 秒、文件版本、持有人與單位條件限制，不能用來取得跨單位或隔離文件。更換策略後，原檔需以生效版複檢才能重新交付。複檢會移除該版內文索引，若新等級達門檻會自動隔離。已送出的位元組無法撤回。

## 9　行為分析與調查

[行為分析程式](../enterprise/analytics.py) 對每個帳號計算最近 24 小時的交付次數、拒絕兌換次數、交付量、非上班時段次數與相異文件數。上班時間設定為台北 08:00 至 19:00 前。近七日交付日均另計。跨單位訊號以最近 24 小時含 doc 編號的 403 紀錄比對目前的部門映射，只代表拒絕請求。

- 歷史樣本來自之前 28 個完整的滾動日，僅包含有活動的帳號日，全組織合併，最多取最近 2,048 筆。未達 14 筆或少於四種不同特徵時只用規則。
- 對五項特徵做 log1p 轉換，Isolation Forest 使用 64 棵樹。自編碼器以標準化後的五個特徵重建輸入，隱藏層三個單元。重建誤差門檻取訓練誤差第 95 百分位和 0.1 的較大值。
- 兩種模型各可加 15 分。每筆拒絕兌換加 15 分，超出兩倍基線或兩次的較大值後，每多一次交付加 10 分。非上班時段每次加 5 分、上限 15 分。跨單位拒絕每次加 10 分、上限 30 分。總分上限 100。
- 模型無自動停權權限。分析師須核對事件、版本關聯、實際核准與批次作業。即時圖譜反映目前資料，不具獨立驗章能力。需封存時使用既有案件簽章與離線驗章程序。
