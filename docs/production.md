# 企業模式部署與驗收

[整體架構](architecture.md) · [安全控制](security.md) · [復原程序](recovery.md) · [評測結果](performance/security-release.md)

本文採用單一 Linux 應用主機、同機 HTTPS 反向代理與一個閘道程序。模型、ClamAV 及工作節點透過私人 Unix socket 或本機服務連線。PostgreSQL、Redis、S3 和企業身分服務可由組織提供。各主機與儲存設備的網路、備份、憑證和存取權仍由部署方管理。

## 一、建立獨立環境

桌面啟動器提供本機帳密工作區，不能直接轉作企業入口。企業模式使用獨立工作目錄、空白 PostgreSQL 資料庫、專用 Redis 和私有儲存桶。採企業模式初始化的資料庫會留下 tc_environment 標記，後續本機模式拒絕開啟。正式簽章金鑰位於 `data/production/`，應限制檔案權限並獨立備份。請勿共用桌面資料卷或五個測試帳號。

使用 Python 3.11。系統需提供 file、Tesseract 英文與繁體中文語言包，以及已完成病毒碼更新的 clamd。模型環境與閘道相依套件分開安裝。

```sh
python3.11 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt -r enterprise/requirements.txt -r enterprise/flow-requirements.txt
python3.11 -m venv .venv-guard
.venv-guard/bin/python -m pip install -r guard/requirements.txt
install -d -m 700 "$HOME/.tracecase-guard"
```

## 二、配置身分與網路

### 帳密與 JWT

在閘道、Worker 及帳號維護終端使用相同的 `TRACECASE_DATABASE_URL`。正式模式設定 `TRACECASE_MODE=production`、`TRACECASE_AUTH=password`、`TRACECASE_ORIGIN`，不設定 `TRACECASE_DIRECTORY`。正式入口必須使用 HTTPS。首次上線前，在受管終端為四種業務角色與平台管理員建立獨立帳號。正式環境不開放匿名初始化。以下代碼為示例，密碼由終端機提示輸入。

```sh
.venv/bin/python -m enterprise.passwords set TC-ADMIN --role admin --unit operations
.venv/bin/python -m enterprise.passwords set FIN-17 --role employee --unit finance
.venv/bin/python -m enterprise.passwords set MGR-02 --role manager --unit finance
.venv/bin/python -m enterprise.passwords set SOC-04 --role analyst --unit security
.venv/bin/python -m enterprise.passwords set AUD-01 --role reviewer --unit audit
.venv/bin/python -m enterprise.passwords list
```

本機 Python 版使用同一組指令，預設連線到 data/documents.sqlite3。Compose 可透過 `./scripts/stack.sh exec gateway python -m enterprise.passwords list` 操作相同命令。用 `disable FIN-17` 停權，用 `set FIN-17` 重設密碼並重新啟用。此維護指令無法變更既有帳號的角色與單位。管理員登入後在「組織與權限」調職、指派角色及管理人員。請維持四種業務角色均有可用人員，避免正式服務重新啟動時驗證失敗。停權不會刪除文件，重新啟用不會恢復已撤銷的分享或工作。請限制資料庫與主機終端的管理權限，備份含帳號摘要，還原時須核對帳號與停權狀態。

### 選配企業單點登入

已有外部目錄時保留原設定。帳密資料庫與外部目錄不可混用。此模式設定 `TRACECASE_AUTH=oidc` 並提供下方目錄。兩種模式使用相同的文件安全服務與 HTTPS 要求。

將 [OIDC 範例](../examples/oidc.json) 複製到受保護目錄。替換 issuer、JWKS、授權及交換端點、API audience 和瀏覽器 client ID。把 redirect_uri 設成企業網址加 `/api/sso/callback`。API audience 和瀏覽器 client ID 必須不同。身分提供者只登記精確的 HTTPS 回呼。外部入口保留 Host 和 Origin，TLS 由同機反向代理終止，禁止直接對外開放 8095。代理不得保存授權標頭、Cookie、上傳查詢字串、回呼參數或文件正文。

以 IdP subject 作為 accounts 的鍵。每個員工有唯一 id、unit 和 role，角色為 employee、manager、analyst 或 reviewer。初始目錄需包含四類角色。異動時先建立完整的新檔，再以同檔案系統的原子替換發布。變更帳號會清除舊工作階段，撤銷相關分享、代理、核准與工作。移除人員時保留歷史身分綁定，不重用舊 id。

| 環境變數 | 配置 |
| --- | --- |
| TRACECASE_MODE | production，同時傳給閘道和 Worker |
| TRACECASE_ORIGIN | 例如 `https://docs.example.org`，不帶結尾斜線 |
| TRACECASE_DIRECTORY | 僅外部登入使用。上述目錄 JSON 的絕對路徑 |
| TRACECASE_OIDC_SECRET、TRACECASE_IDP_CA | 依 IdP 設定，機密用戶端密鑰與私有 CA 路徑 |
| TRACECASE_DATABASE_URL | 專用 `postgresql+psycopg://` 連線字串，限制資料庫權限並啟用 TLS |
| TRACECASE_REDIS | 專用 Redis 連線字串，遠端使用受保護的連線 |
| TRACECASE_BUCKET、TRACECASE_S3_ENDPOINT | 基礎儲存桶與 HTTPS 端點，供相容設定與啟動檢查 |
| TRACECASE_VAULTS | [分區設定](../examples/vaults.json)的絕對路徑，Q 與 L1 至 L5 各使用獨立 HTTPS 主機 |
| TRACECASE_{區名}_ACCESS_KEY、TRACECASE_{區名}_SECRET_KEY | 六組分開發行的服務帳密，例如 TRACECASE_L5_ACCESS_KEY。閘道與 Worker 皆需配置 |
| AWS_DEFAULT_REGION、AWS_ACCESS_KEY_ID、AWS_SECRET_ACCESS_KEY | 依環境提供，亦可使用執行身分的短期憑證 |
| TRACECASE_CLAMD_SOCKET | clamd 服務 socket 絕對路徑，提供閘道與 Worker 使用 |
| TRACECASE_GUARD_SOCKET | 例如 `$HOME/.tracecase-guard/guard.sock`，偵測服務與兩類用戶端須相同 |

機密值由服務管理器注入。請勿寫入專案、瀏覽器或命令歷史。主機執行時不要設定 TRACECASE_CONTAINER。若只使用桌面 Compose，設定主機環境變數不會自動建立或掛載這些外部服務。

### 既有環境升級

先停止收件和背景寫入，完成[聯合備份](recovery.md)。既有 PostgreSQL 若使用 32 位元容量欄位，管理者須在維護窗口執行下列交易。此作業可能鎖表並重寫資料。新資料庫與 SQLite 可略過，桌面容器會自動升級舊欄位。

```sql
BEGIN;
ALTER TABLE tc_versions ALTER COLUMN size TYPE bigint;
ALTER TABLE tc_events ALTER COLUMN bytes TYPE bigint;
COMMIT;
```

正式環境啟用分區前，從舊部署匯出完整快照，用新版還原至空資料庫和空的分區桶，核對摘要及歷史版本後切換服務。舊路徑 `versions/` 在獨立主機模式下拒讀。備份、閘道暫存和檢測程序須按照最高等級保護。詳見[儲存及盲審邊界](drive.md)。

## 三、啟動離線偵測器

模型路徑需包含已驗證來源的 tokenizer、config 及 safetensors 權重。中文模型採二元分類，索引 1 為高風險。可再接入 DeBERTa 和已取得授權的 Prompt Guard 2。沒有配備權重時不得將對應模型計入部署清單。Ollama 需先在同機提供 Judge 模型。

```sh
export TRACECASE_GUARD_SOCKET="$HOME/.tracecase-guard/guard.sock"
export TRACECASE_ZH=/srv/models/zh-injection-mmbert
export TRACECASE_DEBERTA=/srv/models/deberta-v3-base-prompt-injection-v2
export TRACECASE_JUDGE=qwen3:4b-instruct
export HF_HUB_OFFLINE=1
.venv-guard/bin/python -m guard.service
```

若缺少 DeBERTa，省略其變數。選配的第二套模型路徑為 TRACECASE_PROMPT_GUARD。以同一服務使用者執行檢測程序、閘道與 Worker，限制 socket 父目錄為 0700。不得將原文檢測 API 公開。啟動程序會載入本機模型並呼叫 Judge 做格式檢查。模型服務一次接受一筆推論，排隊超過 5 秒時拒絕。閘道的偵測請求逾時設定為 65 秒，偵測失敗回 503。

## 四、預檢及上線順序

在相同服務環境執行下列命令。預檢依模式檢查帳號角色或外部目錄與公開金鑰、資料庫、Redis、儲存桶、OCR 語言、ClamAV 回應與偵測器狀態。預檢不寫入文件，也不代替真實登入與權限測試。

```sh
.venv/bin/python -m enterprise.deployment
.venv/bin/python -m enterprise.server --port 8095 --model qwen3:4b-instruct --embedding bge-m3
```

閘道上線後在另一個同配置的服務程序執行 `.venv/bin/python -m enterprise.worker`。不提供問答和向量模型時可移除兩個模型參數。防護服務依然是企業模式啟動條件。

| 驗收項目 | 預期行為 |
| --- | --- |
| 身分與角色 | 企業登入無角色切換，移除員工後舊工作階段失效，外部來源被拒 |
| 正常交付 | 上傳、同單位申請、主管核准、兌換一次，第二次兌換拒絕 |
| 敏感與受限單位 | 複檢後核對分級，受限單位需要獨立例外覆核，隔離可中止新交付 |
| 防護依賴中斷 | 在測試環境停止 clamd 或模型服務，受影響操作不得繼續發布 |
| 事件與復原 | 比對 SHA-256、簽章公鑰、傳輸量，從備份復原到隔離環境，確認未用授權失效 |
| 容量與精度 | 使用組織核准的代表性樣本驗證誤報、漏報、實際併發與長文件等待時間，確認業務可接受後再開放使用 |

若試辦未通過，先停止外部入口和 Worker，保留事件與資料卷，使用受保護備份復原。不要切換到演練或本機模式對外服務。此儲存庫的測試未涵蓋企業現場的 TLS、真實 IdP、正式病毒碼、跨主機高可用與災難切換。
