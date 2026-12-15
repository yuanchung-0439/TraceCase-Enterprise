# 流程設計中心

[架構總覽](architecture.md) · [安全控制](security.md) · [API 契約](api.md) · [測試數據](performance/studio.json)

文件擁有者能把重複工作設成流程。例如財務人員上傳費用表後，先檢查缺值、加總金額，再依門檻決定由主管或主管與資安共同覆核。每份文件有獨立的工作編號，核准對象固定到文件版本、流程版本及當時的政策。流程的每個出口只執行一個交付動作。

![含分級條件、會簽與報告的流程畫布](assets/studio.png)

## 一個入口，兩種編輯方式

各部門可從「我的文件」選擇已入庫的自有文件，再按左側「流程設計中心」。在文件詳情內按「在流程設計中心編輯」也會帶入選取版本。

![範本、步驟與排程](assets/flows.png)

1. 「快速編輯」支援已解鎖、可閱讀且不超過 256 KiB 的 TXT 和 CSV。左邊點選或拖入 1–8 個步驟，中間調整順序及參數。展開「文件分級」可設定達到門檻與未達門檻時的處理方式。預設 L3 以上需主管覆核。
2. 按「儲存範本」後，在右側選擇文件，按「試算」確認變更，再立即執行或設定日期。在「我的排程」查進度或取消尚未執行的工作。單步文字替換可指定每日或每週 2–52 次，替換文字需含 `{{date}}`，每次重新判定簽核。
3. 如需會簽或更多分支，按「轉到進階畫布」。伺服器先驗證圖形，再建立可編輯草稿。切回快速編輯仍保留原本的步驟。兩邊的版本分別儲存，後續修改不會互相覆蓋。預定時間及週期不會自動移轉。進階畫布的追加文字單步上限為 100 字。
4. 快速編輯的主管待辦在「編輯覆核」，進階畫布的待辦在「執行與簽核」。授權同部門成員閱讀文件不代表可以替擁有者執行編輯。

```mermaid
flowchart LR
  F["我的文件 · 選取版本"] --> Q["快速編輯 · 1 至 8 步"]
  Q --> P["儲存個人範本"]
  P --> T["試算 · 立即或預約"]
  Q -->|帶入文件與分級| C["驗證節點與連線"]
  C --> G["進階畫布 · 儲存版本"]
  G --> B["試跑 · 批次或事件"]
  T & B --> A{"版本、權限與簽核"}
  A -->|核可| W["Worker · 執行與複檢"]
  A -->|拒絕| X["停止並保留紀錄"]
  W --> R["發布新版或交付結果"]
```

## 從上傳到取得簽章報告

1. 在文件中心以員工登入，上傳 UTF-8 文件。測試可使用 `Travel reimbursement requires an invoice.`。點工作區左側「流程設計中心 → 進階畫布」。
2. 預設範本「機敏文件分級覆核」含兩條路徑。選取「敏感等級 ≥」，把門檻改成 `L1`，讓這份普通文件也經過會簽。單擊連線再點「計算 SHA-256」可在該段插入檢查。拖曳模組到空白處會建立獨立節點，從下方圓點連到下一個節點上方。分支須各接一條「是」及「否」。選線後可移除。
3. 按「驗證」檢查圖形，接著「儲存版本」。修改後須另存新版，既有工作使用原本的版本。要讓同部門重複使用，選「另存並送審共用」，其他有審核權的人從「範本與版本」載入待審項目後核准。
4. 在「試跑與執行」將文件拖到畫布即可試跑。檢視節點狀態、耗時及遮罩節錄。試跑會呼叫流程要求的檢測與模型服務，會寫入預覽事件，不會排程、索取簽核或執行終點動作。
5. 勾選目標，選填預約時間後按「建立工作」。多選時按「預覽結果」只處理清單中第一份，確認建立後每份各有工作。成功入列後可從「執行與簽核」暫停、繼續或取消。
6. 主管及資安人員各自登入「流程設計中心 → 執行與簽核」，核對工作編號、文件版號、節點紀錄及流程圖，分別核准。任一人退回即停止。核准工作不授予文件下載權。
7. 建立者回到「執行與簽核」下載簽章報告。選「檢視流程圖」會將完成、略過、等候和耗時標在原圖上。發布新版本後回到工作區重新選擇當版。

桌面版可在啟動終端為 FIN-17、MGR-02、SOC-04 分別設定密碼。正式帳號由部署管理者維護。只有測試站的 `--demo` 可直接切換身分。

## 平台分工與信任邊界

```mermaid
flowchart TB
  A["React Flow · TypeScript<br/>模組庫、連線、屬性、歷史版本"] --> B["FastAPI · JWT / OIDC<br/>請求長度、角色、單位"]
  B --> C["Pydantic · NetworkX<br/>欄位、拓撲、必經關卡"]
  B --> D["資料庫授權與版本檢查"]
  C --> D
  D --> E[("SQLAlchemy<br/>流程、工作、投票、事件")]
  E --> F["本機 Scheduler 或 Redis 派工"]
  F --> G["Worker · 執行各拓撲層"]
  G --> H["Langflow lfx · 獨立程序"]
  G --> I["DLP · ClamAV · 遮罩"]
  I --> J["Ollama · 選句與向量"]
  G --> K{"等待、失敗或提交"}
  K -->|等待| E
  K -->|提交| L["重新核對政策、版本、租約"]
  L --> M["Ledger · 文件與證據"]
  L --> N["外部通知佇列"]
  N --> O["獨立傳送程序 · HTTPS"]
  B -->|SSE 狀態摘要| A
  classDef store fill:#e0f4ed,stroke:#278675,color:#163948
  class E,L,M store
```

| 階段 | 實作位置 | 資料和責任 |
| --- | --- | --- |
| W1 畫布 | [Canvas.tsx](../studio/Canvas.tsx) · [graph.ts](../studio/graph.ts) | React Flow 負責座標、端點、拖放及縮放。Zustand 保存最多 50 次歷史快照。自動排版依前驅層次排序 |
| W2 節點契約 | [workflow_graph.py](../enterprise/workflow_graph.py) | 節點代碼、用途、參數標籤由伺服器提供。Pydantic 拒絕額外欄位，參數再按模組驗證 |
| W3 執行引擎 | [workflow_ops.py](../enterprise/workflow_ops.py) | NetworkX 產生拓撲層。單一工作每層最多 4 條執行緒，各分支以不可變 Frame 傳遞文字、分段或金額 |
| W4 存取控制 | [workflows.py](../enterprise/workflows.py) · [identity.py](../enterprise/identity.py) | 身分由請求決定。部門、文件擁有者、鎖定、隔離、流程能見度、工作狀態和投票資格在後端判斷 |
| W5 文件處理 | [inspection.py](../enterprise/inspection.py) · [ledger.py](../enterprise/ledger.py) | TXT、CSV 讀 UTF-8。PDF、XLSX 走既有擷取程序。僅 TXT 和 CSV 可由流程發布新版 |
| W6 文字與推論 | [jobs.py](../enterprise/jobs.py) · [flow_worker.py](../enterprise/flow_worker.py) · [answers.py](../enterprise/answers.py) | 文字操作以 lfx 執行並比對預期輸出。摘要與問答由本機模型選取已遮罩句子 |
| W7 檢索 | [retrieval.py](../enterprise/retrieval.py) | 流程內檢索使用目前分段。私人索引終點使用原版遮罩文字，每段 900 字，重疊 100 字，供文件中心搜尋 |
| W8 安全與覆核 | [security.py](../enterprise/security.py) · [dlp.py](../enterprise/dlp.py) | 上傳、參數、模型輸入及發布各自檢查。等待核准時僅保存關卡指紋與證據，不持有資料庫鎖 |
| W9 排程 | [worker.py](../enterprise/worker.py) · [jobs.py](../enterprise/jobs.py) | SQL 記錄狀態，Redis 只傳工作編號。受租約保護的 Worker 可由獨立容器執行 |
| W10 範本與事件 | [index.tsx](../studio/index.tsx) · [library.py](../enterprise/library.py) · [catalog.py](../enterprise/catalog.py) | 內建範本、版本另存、事件綁定、個人文字子流程、拖入文件試跑及批次啟動 |
| W11 草稿與追溯 | [workflow_graph.py](../enterprise/workflow_graph.py) · [seal.py](../enterprise/seal.py) | 文字產生候選節點，執行圖以 inputs 追溯實際路徑，Ed25519 簽署結案快照 |
| W12 監控與驗收 | [Monitor.tsx](../studio/Monitor.tsx) · [測試](../tests/test_studio.py) · [壓測](../benchmarks/studio.py) | SSE 變更通知、狀態篩選、逐步耗時、權限負向測試、效能與交付檢查 |

## 節點契約與執行次序

[下載費用核銷範例](../examples/expense-workflow.json)，在工具列按「匯入流程 JSON」。用下列資料建立 `expenses.csv` 並上傳。合計為 10300，試跑會選擇雙人會簽。將第一筆改成 800 後另存新檔，即可測試主管單簽。

```csv
item,amount
hotel,9800
taxi,500
```

一個流程有 2–100 個節點、1–200 條有向邊及唯一觸發器。ID 由英文字母起始，最多 48 個英數、底線或連字號。參數 `arg` 最多 100 字，`value` 最多 200 字。流程名稱最多 60 字。工作區可以匯入和匯出 JSON，伺服器只接受註冊的節點。流程名稱、參數和座標會保存，請勿輸入密碼、個資或機密原文。

```mermaid
flowchart LR
  A["手動、排程或上傳"] --> B["CSV 缺值檢查"]
  B --> C["加總 amount 欄"]
  C --> D{"金額至少 10000"}
  D -->|是| E["主管及資安會簽"]
  D -->|否| F["部門主管核准"]
  E --> G["一致內容匯合"]
  F --> G
  G --> H["平行分支"]
  H --> I["檢查提示注入"]
  H --> J["SHA-256"]
  I --> K["一致內容匯合"]
  J --> K
  K --> L["稽核報告"]
```

- 一般節點只有一條 `next` 輸出。條件節點各有一條 `yes` 及 `no`，未走的路徑標記 `skipped`。不可重複來源與目標、成環、懸空或有第二個起點。
- `parallel` 連出 2–8 條路徑，必須重新匯合。`merge` 與 `join` 接受 2–8 條輸入，僅計算當次走過的路徑。前者要求所有有效 Frame 相等，後者依邊的輸入順序用換行串接文字。每次只允許一個有效終點。
- `sum` 把十進位總額放進 Frame，`total` 讀取總額。`split`、`retrieve`、`rank`、`semantic` 寫入分段，`context` 取出文字。重新產生文字會清空先前的總額和分段。缺少必要輸入時工作失敗。
- 驗證按結構、參數和安全條件檢查。資料內容相關的檢查要靠試跑，例如 CSV 欄名、文件格式、匯合內容是否相同或查詢能否找到引用。

### 12 類模組的參數與輸出

下表採用 API 代碼。`arg`、`value` 依欄位列出的順序配置。畫布從 `GET /api/studio/catalog` 取得中文標籤。每類有 8 個模組。

| 分類 | 模組 | 實際行為與限制 |
| --- | --- | --- |
| 觸發器 | `manual`、`upload`、`update`、`folder`、`restore`、`unlock`、`grant`、`tagged` | 手動或單次預約、新文件、人工升版、移入指定路徑、回收桶還原、解除鎖定、新增分享或人工設定標籤。以本人事件為限 |
| 文字編輯 | `replace`、`append`、`trim`、`uppercase`、`lowercase`、`normalize`、`prefix`、`template` | 前五項使用 lfx。替換接收原文及替代值，追加與標題接收文字。正規化採 NFKC，範本須恰含一個 `{{text}}` |
| 逐行處理 | `dedup`、`filter`、`exclude`、`sort`、`clean`、`first`、`last`、`number` | 保留首次出現行、按包含文字保留或移除、排序、移除空白行、取前後 1–10000 行、加上行號 |
| 文件與表格 | `csv`、`amount`、`sum`、`json`、`parse`、`stats`、`diff`、`profile` | 欄名以逗號分隔，金額篩選接欄名及下限，加總接欄名。另可轉成行陣列、重取原文、統計、比較上版位元組及計算缺值。缺值統計不會自動退件 |
| 安全檢查 | `antivirus`、`dlp`、`mask`、`injection`、`secret`、`classify`、`snapshot`、`hash` | 重掃原始位元組、分析欄位、遮罩、檢查注入與機密、取當版分級、保存版本與策略識別、計算目前文字雜湊。注入及機密使用相同防護管線 |
| 知識與模型 | `summary`、`question`、`extract`、`split`、`retrieve`、`rank`、`semantic`、`context` | 摘要、問題選句、日期與金額規則擷取、100–4000 字分段、詞項交集、按長度校正、向量內積、取前 1–20 段。檢索節點接查詢文字 |
| 條件與路由 | `level`、`contains`、`format`、`unit`、`large`、`risk`、`total`、`all` | L1–L5 門檻、包含文字、副檔名、部門代碼、檔案位元組下限、當版是否命中敏感欄位、金額門檻、同時包含兩詞 |
| 流程控制 | `parallel`、`merge`、`join`、`delay`、`subflow`、`any`、`assert`、`forbid` | 平行、一致匯合、串接文字、延後 1–86400 秒、引用個人線性範本 ID、符合任一詞分支、要求包含或禁止指定文字 |
| 跨角色簽核 | `manager`、`analyst`、`reviewer`、`assigned`、`joint`、`either`、`triple`、`compliance` | 主管、資安、稽核、指定主管帳號、主管加資安、主管或資安、三方會簽、資安加稽核 |
| 文件管理 | `publish`、`tag`、`move`、`lock`、`archive`、`revoke`、`isolate`、`untag` | 重檢發布、取代標籤、移入資料夾、鎖定、移入指定資料夾並鎖定、撤回所有分享與他人未完成申請、隔離、移除標籤 |
| 證據與追溯 | `lineage`、`cite`、`metadata`、`access`、`versions`、`indexinfo`、`folderinfo`、`integrity` | 事件筆數、逐行核對遮罩原文、格式與容量、分享數、版本數、索引段數、歸檔深度、重讀當版驗證雜湊 |
| 檢索與交付 | `index`、`vector`、`notify`、`report`、`stop`、`webhook`、`unindex`、`keywords` | 詞組或向量索引、在工作清單顯示通知標題、完成報告、停止並標成取消、投遞核准事件、移除索引、產出前 1–50 個高頻詞。高頻詞可接下一步 |

## 角色、版本與會簽

| 身分 | 設計與共用 | 文件執行 | 工作核准 |
| --- | --- | --- | --- |
| 員工 | 可保存、提交與使用同部門共用版 | 僅本人可編輯文件，可取消本人工作 | 不可核准自己的工作 |
| 主管 | 可設計、審核同部門其他人的範本 | 不可代替員工執行 | 僅同部門主管關卡，指定主管須帳號相符 |
| 資安分析師 | 可設計及送審 | 不可代替員工執行 | 跨部門資安關卡，可依編號匯出結案證據 |
| 稽核覆核人 | 可設計、跨部門審查他人範本 | 不可代替員工執行 | 跨部門稽核關卡，可依編號匯出結案證據 |

```mermaid
sequenceDiagram
  participant E as 文件擁有者
  participant G as API
  participant D as SQL
  participant W as Worker
  participant M as 主管
  participant S as 資安
  E->>G: 送出版本及目標清單
  G->>D: 鎖定文件並建立各自的工作
  W->>D: 取得工作租約及來源摘要
  W->>W: 執行到雙人會簽
  W->>D: 保存節點指紋與待審角色
  M->>G: 核准節點與指紋
  G->>D: 檢查部門、版本及待審狀態後記票
  W->>D: 重算後等待另一角色
  S->>G: 核准相同工作與關卡
  G->>D: 記票並重新入列
  W->>W: 重讀來源，核對指紋與投票人
  alt 來源、政策、權限或租約失效
    W->>D: 停止提交，保留原版本
  else 通過
    W->>D: 提交終點結果與事件
    E->>G: 下載 Ed25519 簽章快照
  end
```

關卡指紋涵蓋節點 ID、當前文字、總額、分段與政策版本。投票屬於特定工作，該工作另綁定來源雜湊、流程 ID、文件和版號。續跑會從頭重算純處理步驟。模型選句改變時舊指紋不通用。每次恢復均重查投票人的有效角色與部門。並行分支遇到多個待審點，依拓撲順序逐一等待。

部門共用與工作核准分開。提案者不可審核自己的共用申請，個人範本仍可自行執行。引用個人線性子流程時，若原有路由是拒絕或需主管覆核，必須使用原範本程序。這類引用不可分享。`isolate` 及 `webhook` 的所有到達路徑都必須經過必需資安票的關卡，執行時再比對本次有效路徑的實際資安票。

## 排程、交易與復原

```mermaid
stateDiagram-v2
  [*] --> queued
  queued --> running: 到期領取租約
  queued --> review: 建立者暫停
  running --> review: 等待核准
  review --> queued: 恢復或核准
  running --> queued: 延遲或可重試錯誤
  running --> completed: 交易提交
  running --> failed: 不符合條件或耗盡重試
  review --> cancelled: 退回或取消
  queued --> cancelled: 取消
  running --> cancelled: 取消或停止節點
  completed --> [*]
  failed --> [*]
  cancelled --> [*]
```

| 表格 | 主要欄位 | 一致性 |
| --- | --- | --- |
| `tc_workflow_versions` | id、owner、unit、parent、spec、digest、state、reviewer | 圖形只新增版本。共用審核更新可見狀態。載入時檢查規範化 JSON 的 SHA-256 |
| `tc_workflow_triggers` | actor、event、folder、flow | 前三欄為複合主鍵，同一事件及路徑先解除再改綁 |
| `tc_edits` | id、actor、doc、version、due、state、params | 與線性排程共用文件工作鎖，params 記錄租約、流程與延遲截止點 |
| `tc_workflow_runs` | job、flow、revision、source、waiting、votes、timeline | 一項工作一筆。timeline 保存最近一次評估的節點、輸入、耗時及統計。votes 保存累積投票 |
| `tc_events` | actor、kind、doc、version、reason | 追蹤入列、執行、簽核、取消、發布及交付。依工作編號串接 |
| `tc_workflow_delivery` | job、channel、destination、attempt、due、state | 一工作一則外部事件。保存端點雜湊，送件狀態與文件工作分開 |

批次依文件 ID 取得鎖，最多 100 份。任一目標不符時整批不入列。入列成功後各工作獨立提交。預約最遠 90 天。自動事件與原操作在同一交易登記，當版已有工作時寫入略過事件。工作產生的升版、移動及標籤變更不再觸發新工作。

Redis 模式每次領取都換新租約，逾 180 秒或可重試的服務錯誤最多嘗試三次。提交時核對租約可阻止遲到的舊執行者寫回。單機模式遇重啟會將中斷工作標為失敗。從備份還原時，取消未結工作、移除事件綁定並取消未送出的外部通知。升版會經原文件入口重掃並核對當前政策。一般處理節點只改記憶體，若終點是報告、索引或通知就不會寫回編輯後的文字。

## 模型與防護

```mermaid
flowchart LR
  A["流程描述"] --> B["DLP 與提示檢查"]
  B --> C{"可用的本機模型"}
  C -->|有| D["JSON Schema 白名單"]
  C -->|無或回應無效| E["依關鍵字產生候選步驟"]
  D --> F["手動觸發至報告的草稿"]
  E --> F
  F --> G["人工檢查及另存"]
  H["當版文件"] --> I["擷取、遮罩及阻擋受限內容"]
  I --> J["詞組或向量檢索"]
  J --> K["模型只選句子編號"]
  K --> L["以原文重建引用"]
```

模型入口固定為本機 `127.0.0.1:11434`。在 API 與獨立 Worker 所在環境分別設定 `TRACECASE_WORKFLOW_MODEL=qwen3:4b-instruct` 及 `TRACECASE_WORKFLOW_EMBEDDING=bge-m3:latest`。容器內的回環位址只通往該容器，預設桌面部署未包含這兩個模型。無模型時可建規則草稿、做詞組檢索及擷取式摘要，問答和向量功能需要相應模型。草稿最多 8 個候選步驟，不能直接啟用排程、隔離文件或發送通知。

文字文件及中間結果上限為 256 KiB。模型與完整擷取上限為 48,000 字，向量檢索最多 60 段，問答最多取前 30 句、每句 400 字。摘要最多回傳 4 個模型選句，未使用模型時取最多 3 句。預覽僅回傳前 800 字遮罩文字。流程拖入的安全節點提供額外檢查，移除節點不會停用上傳和發布的系統防護。ClamAV 重掃必須取得 clean，未配置會停止該工作。深度辨識服務設定與上線驗收見[資安手冊](security.md)。

## 外部通知

管理者在 API、Worker 和傳送程序的環境設定相同的 `TRACECASE_CONNECTOR_OPS`，值為已核可的 HTTPS 端點。只接受預設連接埠或 443，禁止網址帳密、查詢參數、片段、重新導向及環境代理。畫布只能填 `OPS` 等代碼。應在部署網路限制傳送程序可連線的目的地。

用 `TRACECASE_DATABASE_URL` 指向同一資料庫，執行 `python -m enterprise.workflow_delivery`。每次最多領取 100 筆到期事件，可由既有工作排程器週期執行。預設沒有啟用傳送程序。POST 僅含 `event`、`job`、`document` 和 `version`，不送文件、檔名、模型結果、使用者或簽核人。端點撤除或雜湊變更時取消。接收端須依 `Idempotency-Key` 去重。HTTP 失敗最多嘗試三次，最後一次領取後若程序中斷且收件狀態不明，重新掃描時標記 `unknown`。工作完成只代表已寫入通知佇列，收到成功回應才標記 `sent`。

## 建置及驗證

```sh
npm ci --ignore-scripts
npm run build:studio
python -m enterprise.contract
python -m unittest discover -s tests
python -m benchmarks.studio
python -m benchmarks.studio_models
```

原始碼在 `studio/`，建置結果隨部署包放在 `enterprise/static/workbench/`。一般使用者不需安裝 Node.js。最後一項須有本機模型。使用全新的演練資料庫在 8094 啟動測試服務後執行 `BROWSER_CHANNEL=chrome node tests/studio.cjs`。測試會新增合成文件和流程。測試資料庫不可指向正式環境。

已結束的工作可用 `python -m enterprise.seal workflow-1.json --public signing.pub` 驗證。公鑰應從可信主機另行取得。簽章覆蓋匯出當下的報告，後續通知狀態可能再更新。此簽章可驗證報告來源及內容完整性，無法證明收件端已執行後續業務操作。

## 效能與驗收數據

[原始數據](performance/studio.json) · [模型驗證](performance/studio-models.json) · [執行腳本](../benchmarks/studio.py)

本次於 macOS arm64、Python 3.11.9、暫存 SQLite，以 20 份各 1,290 位元組合成文件執行。計時範圍為 Python 服務層，每列獨立計時。20 項工作均通過主管關卡並完成。下表不含瀏覽器、網路、人工等候、Redis 或外部通知延遲。P95 採排序後第 ⌈0.95 × N⌉ 筆。

| 服務操作 | 次數 | 並行數 | P50 毫秒 | P95 毫秒 | 每秒操作數 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 模組目錄 | 40 | 4 | 1.095 | 1.937 | 3114.41 |
| 100 節點圖形驗證 | 100 | 4 | 0.448 | 5.871 | 1444.72 |
| 儲存版本 | 20 | 4 | 0.458 | 24.133 | 749.54 |
| 主管權限過濾 | 40 | 4 | 0.771 | 1.213 | 4606.77 |
| 文字轉換預覽 | 20 | 4 | 0.908 | 28.148 | 391.63 |
| lfx 大寫子程序 | 4 | 2 | 5318.423 | 5605.219 | 0.38 |
| 擷取摘要與原文核對 | 20 | 4 | 4.507 | 25.288 | 461.63 |
| 獨立工作入列 | 20 | 4 | 0.925 | 51.112 | 246.0 |
| 執行至主管關卡 | 20 | 4 | 2.575 | 52.438 | 186.15 |
| 主管核准 | 20 | 4 | 0.891 | 28.021 | 389.86 |
| 續跑與提交報告 | 20 | 4 | 2.66 | 80.054 | 169.14 |
| 規則草稿 | 40 | 4 | 0.078 | 0.119 | 10136.74 |
| 讀取與簽章 | 20 | 4 | 1.644 | 3.247 | 1972.08 |

lfx 子程序每次都建立暫存環境並載入依賴。4 次樣本的 P95 等於最大值，適合判讀冷啟動成本，不能用來推估企業尖峰容量。若要連續做多個文字操作，可先儲存線性範本，再用子流程一次交給 lfx。

[本機模型驗證](../benchmarks/studio_models.py)使用一份合成差旅辦法，單次草稿 2.504 秒、選句 0.518 秒、向量檢索 1.634 秒。Qwen3 產生 `manual → mask → manager → report`，問答引用第 1 句。BGE-M3 找到包含發票的段落並通過逐行核對。這是一筆整合驗收，無法據此判定模型整體準確率。

[整合測試](../tests/test_studio.py)涵蓋圖形驗證、跨帳號拒絕、雙人會簽、舊簽核入口、權限撤銷、文件與政策變更、CSV 路由、延遲、批次回滾、隔離，以及以模擬接收端驗證通知重試。另以 [Playwright](../tests/studio.cjs) 驗證拖放節點、拖入文件、員工送件、主管核准及下載簽章檔案。
