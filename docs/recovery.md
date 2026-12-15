# 聯合備份與復原

[返回架構](../README.md#工作節點與復原) · [封存程式](../enterprise/archive.py) · [容器驗收](../benchmarks/cluster.py)

復原單位是一個組織的 SQL 資料與所有仍被引用的原檔版本，包括回收桶。工具逐表複製並將原檔放進可攜式 SQLite 快照。未被引用的物件、外部目錄設定、金鑰、模型及 Redis 暫存佇列不在快照內。

隔離區的待審檔也會進入受保護的快照。工具逐段驗證長度與 SHA-256，再比對整檔。還原時取消未結案的收件單並清空 Q 分段，保留歷史簽核及復原事件。版本依檢測等級寫回各自儲存區。舊的唯讀收據仍需原簽章金鑰驗證，請限制備份操作人員並分離保管金鑰。

## 執行前

- 在受保護的主機安裝專案相依套件，將工作目錄放在加密磁碟，設定 `umask 077`。快照與編輯範本含敏感內容，簽章不提供機密性。預留多份完整資料的暫存空間。
- 分別設定來源、備份及復原三組環境。工具讀取 `TRACECASE_BUCKET`、`TRACECASE_S3_ENDPOINT`、AWS SDK 憑證與區域。匯出及復原另需 `TRACECASE_DATABASE_URL`。來源及復原端需使用各自的 TRACECASE_VAULTS 與六組服務帳密，桌面版應保留 TRACECASE_ZONE_BUCKETS=1。每一步都以當前環境決定來源或目的地。
- 來源僅需 SQL 及物件讀權限。備份桶需事先啟用 Object Lock，寫入者需上傳與設定保留期權限。限制繞過 Governance、刪除和覆寫版本的權限。保留到期不會自動刪除。復原端需建表、新增資料及物件讀寫權限。
- 將來源私鑰位置設為 `SIGNING_KEY`，從可信管道取得的原始公鑰位置設為 `VERIFY_KEY`。來源使用簽署案件的 Ed25519 金鑰，復原查驗不需要私鑰。勿把金鑰和備份放在同一個儲存桶。

## 匯出與異地複製

在來源環境執行。匯出使用 PostgreSQL REPEATABLE READ 唯讀交易，逐一驗證原檔大小和 SHA-256。任一物件遺失或案件簽章錯誤，當次快照不得用於復原。大型資料庫應監控長交易時間及空間。

```sh
umask 077
python -m enterprise.archive export ./snapshot --key "$SIGNING_KEY"
```

切換至備份桶環境。命令產生隨機前綴，保留該值供復原時指定。以另一個站點的端點與帳號執行，才能測試實際異地連線。

```sh
prefix=$(python -m enterprise.archive replicate ./snapshot --days 30 --key "$SIGNING_KEY")
printf '%s\n' "$prefix"
```

三個物件分別為 `snapshot.db`、`manifest.json`、`retention.json`。收據簽署前綴、到期時間與清單摘要，清單簽署快照雜湊。若複製中斷，沒有完整三件組的前綴不可用。重試會使用新前綴。

## 驗章與還原

在備份桶的**唯讀環境**執行取回。先查驗保留收據和快照簽章，並核對每個文件版本。`./verified` 必須尚未存在。

```sh
python -m enterprise.archive fetch ./verified --prefix "$prefix" --key "$VERIFY_KEY"
```

切換到全新的資料庫和空白物件桶，保持閘道和工作節點停機。還原會建立資料表，寫入新物件、回讀比對與重設流水號。物件寫入與 SQL 提交分開，失敗後可能留下物件，重試請使用新的空白目標。

```sh
python -m enterprise.archive recover ./verified --key "$VERIFY_KEY"
```

1. 比對匯出的 versions 與還原物件數，抽查原檔及雜湊，驗證已結案報告。確認分享、代理已清除，未兌換授權失效，傳輸中標為 unknown，未完成的編輯已取消。
2. 從獨立保管處配置原簽署金鑰與身分目錄。使用專用的空白 Redis，避免其他環境的任務編號進入復原庫。不得讓兩個閘道同時對同一庫寫入。
3. 在隔離環境驗證新文件可取得後續編號，確認權限與備份時間符合要求，再依組織程序切換流量。工具不會自動切換線上服務。

## 驗收

`./scripts/verify-stack.sh` 需要 Docker、Compose、curl、OpenSSL、Python 3 及空閒的 8095、9095、3095。腳本以獨立 Compose 專案啟動，僅中斷該專案的工作節點，結束時移除該專案的暫存資料卷。測試包含簽章案件、物件保留回查、四套空白目標及還原後升版核對。結果見[分階段報告](performance/README.md#容器故障與復原)。
