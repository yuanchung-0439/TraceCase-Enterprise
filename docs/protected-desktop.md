# 桌面版防護部署與驗收

[部署手冊](deploy.md) · [收件及盲審](drive.md) · [API](api.md) · [企業部署](production.md) · [驗收原始數據](performance/protected-drive.json)

桌面版只有一個文件入口。瀏覽器透過 8095 登入，閘道處理上傳與查找，兩個工作節點在發布新版時重做檢查。檢測服務沒有對外 HTTP 連接埠。這套配置使用同一台 Docker Desktop 和同一組 MinIO 的分級儲存桶。跨主機隔離、企業入口及正式金鑰管理請依企業部署手冊配置。

## 啟動前準備

1. 在主機啟動 Ollama，準備 `qwen3:4b-instruct` 和 `bge-m3`。以 `ollama list` 確認。缺少模型時分別執行 `ollama pull qwen3:4b-instruct` 與 `ollama pull bge-m3`。Docker Desktop 透過 [host.docker.internal](https://docs.docker.com/desktop/features/networking/networking-how-tos/) 連至主機，應限制 11434 的網路存取。
2. 將經核准的中文注入分類器與 DeBERTa 分別放到 `data/protection/models/zh` 和 `data/protection/models/deberta`。本次使用zh-injection-mmbert及 DeBERTa v3 Base Prompt Injection v2。每個資料夾須提供 config.json、tokenizer 和 safetensors。使用二元分類器，標籤 1 表示風險。模型以唯讀方式掛載，程序禁止從模型平台即時下載。權重、密碼與本機資料不隨部署包分發。
3. 在部署目錄建立 `data/protected.env`，內容如下。啟動器依這個設定檔載入 [Compose 防護設定](../compose.protected.yaml)。未配置的全新安裝僅啟用基礎規則。

```dotenv
TRACECASE_CHAT_MODEL=qwen3:4b-instruct
TRACECASE_VECTOR_MODEL=bge-m3
TRACECASE_AV_PLATFORM=linux/amd64
```

4. 執行 `./TraceCase.command start` 或 Windows 的 `.\TraceCase.cmd start`。首次建置需要連網取得映像與相依套件。ClamAV 會載入病毒碼，防護程序會載入兩個分類器並呼叫本機模型。等到顯示 `ClamAV / Presidio / zh / DeBERTa / Ollama OK` 和兩個工作節點就緒後登入。重啟前先確認 Ollama 正在執行。

macOS 已準備離線映像時，可在上述檔案加上 `TRACECASE_PREBUILT=1`。此時啟動器使用現有的 `tracecase-gateway:local`、`tracecase-guard:local` 和其他本機映像。更新程式時先建置並驗證新映像，再切換標籤。若要恢復自動建置，移除這一行並保留防護設定檔。

## 信任邊界

```mermaid
flowchart TB
  U["所有部門 · 我的文件"] --> G["JWT 閘道 · 127.0.0.1:8095"]
  W["兩個 Worker · 編輯輸出"] --> A
  G --> A["clamd · 串流檢查"]
  A -->|命中或無法確認| X["拒絕入庫 · 稽核事件"]
  A -->|通過| B{"能否完整解析與檢測"}
  B -->|超出自動範圍| Q[("Q · 人工查核")]
  B -->|可解析| D["規則、憑證與機密詞"]
  D -->|風險| X
  D -->|本機 Unix socket| S["Presidio · spaCy · 台灣辨識器"]
  S -->|遮罩文字| C["中文分類器與 DeBERTa"]
  C -->|需複核| J["Ollama · Qwen"]
  C -->|確定判定| P{"風險與分級政策"}
  J --> P
  P -->|封鎖| X
  P -->|指定人員簽核| Q
  Q --> R["核對指紋、權限、簽章與雜湊"]
  R --> V[("L1 至 L5 版本儲存桶")]
  P -->|可直接入庫| V
  V -->|本人可讀且已建立索引| E["BGE-M3 語意檢索 · Qwen 引文選擇"]
```

- [ClamAV 容器](https://docs.clamav.net/manual/Installing/Docker.html)透過 Unix socket 接收原始位元組。[FreshClam](https://docs.clamav.net/manual/Usage/SignatureManagement.html) 每日排定四次更新檢查，病毒碼保存在獨立資料卷。以 `docker exec tracecase-antivirus-1 clamdscan --version` 查核版本。管理員未設定配額時，仍受磁碟及掃描器限制。此部署串流上限 1,024 MiB、單檔掃描上限 512 MiB，已開啟超限告警。命中報警或掃描無法完成時拒絕收件。
- 已知格式解析失敗會拒絕。超過 8 MiB 或不支援的格式在防毒檢查後進人工程序。啟用深度檢測後，擷取文字超過 48,000 字時仍執行本機規則，通過後最低為 L4，須人工查核。不得把未受完整檢測的內容送入索引或問答。
- [Presidio Analyzer](https://microsoft.github.io/presidio/analyzer/) 在私人 socket 後執行，原文只供本機辨識。分類器處理遮罩後文字。需要複核時 Qwen 只回傳阻擋與否。服務離線或回應無效時，需深度檢測的上傳停止。語意檢索使用 BGE-M3，問答模式以伺服器核對的原句作為引用。
- 管理者從「資安管理中心 → 防護策略」檢查服務狀態。ClamAV 狀態以實際送檢一段無害資料取得。`status` 另查詢 Ollama 模型清單，功能驗收再核對推論及引用內容。機密文件的簽核資格不包含原文讀取權。

## 2026-12-15 驗收

使用五個臨時 JWT 帳號，分屬財務、人資、資安與稽核四個部門。測試專案使用獨立 PostgreSQL、Redis、MinIO、簽章金鑰與隨機回環連接埠，僅共用運行中的檢測 socket 和本機 Ollama。測試後移除該專案及其暫時資料卷。ClamAV 1.5.5 的病毒碼版本為 28212。個別耗時為單次觀測，包含本機 HTTP 往返。

| 操作 | 實測結果 |
| --- | --- |
| 各部門上傳與共用 | 5 個帳號都可上傳。同部門授權後可以閱讀及留言，撤回後回 403。跨部門授權和讀取均回 403 |
| 檢測與遮罩 | 合成地址辨識為 TW_ADDRESS，兩模型分數約 0.974、0.060，觸發 Qwen 複核。線上閱讀不含原地址 |
| 防毒與注入 | [EICAR 無害測試檔](https://www.eicar.org/download-anti-malware-testfile/) 回 422，稽核事件含 malware。受限指令建立封鎖收據，無法改用核准入庫 |
| 分級隔離 | L4 送審 377 ms，資安放行 21 ms。資安本人提交的文件不能自審。12 MiB 檔案分為三塊，未明確確認人工查核時拒絕放行 |
| L5 盲審 | 送審 763 ms。資安與提前表決的稽核人被拒。主管用時 7 ms，稽核用時 17 ms。舊指紋回 409。Ed25519 報告驗證成功 |
| 交付 | L5 禁止線上閱讀和索引。另申請一次下載後比對原始位元組，重複取用回 403。結束時 Q 為空 |
| 查找與問答 | 建立語意索引 2,160 ms，查找 583 ms，相似度 0.8971。Qwen 問答 2,022 ms，命中一則含發票的引用 |
| 背景發布 | 主管在個人工作區套用範本，經 Redis、Langflow、重檢及升版約 5.17 秒，讀回 v2 內容一致 |

兩路並行各部門輪流上傳同一段短文字，共 10 次，10 次均通過。P50 為 504 ms，P95 為 653 ms，每秒完成 3.74 次。P95 採最近排名法，這組樣本的 P95 即最大值。此結果只反映這台主機的小檔負載，沒有涵蓋大型 PDF、掃描圖片或尖峰多人排程。

已啟動保護服務的開發機可在專案根目錄執行下列命令。使用本機最新映像及預設模型。測試會對共用檢測服務帶來短暫負載。

```sh
.venv/bin/python -m benchmarks.protected_drive --output data/protected-check.json
```
