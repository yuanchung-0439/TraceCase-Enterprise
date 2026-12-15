# TraceCase 一鍵部署手冊

登入後從「我的文件」開始。批次上傳後，點選已入庫文件即可閱讀與討論。「我的上傳」列出待審單、攔截原因類別及放行人。參閱[文件協作與盲審](drive.md)。需要自動化時，再從「流程設計中心」載入範本。部署包已包含畫布及 `examples/expense-workflow.json`，可在工具列匯入。會簽範例需分別建立員工、主管、資安人員的密碼。完整步驟請見[流程手冊](workflow-studio.md)。

在自己的電腦執行企業文件中心。先安裝 Docker Desktop，完整解壓縮部署包，再雙擊下表中的啟動檔。第一次建置需要連網下載映像及套件。主機不必另裝 Python、Node.js 或資料庫。

| 作業系統 | 首次安裝 | 雙擊啟動 | 雙擊停止 |
| --- | --- | --- | --- |
| macOS | [Docker Desktop for Mac](https://docs.docker.com/desktop/setup/install/mac-install/) | `TraceCase.command` | `Stop-TraceCase.command` |
| Windows | [Docker Desktop for Windows](https://docs.docker.com/desktop/setup/install/windows-install/) | `TraceCase.cmd` | `Stop-TraceCase.cmd` |

> **登入網址**　[http://127.0.0.1:8095](http://127.0.0.1:8095)　只在部署的電腦開放。所有角色使用同一網址。Python 與容器版分開保存資料，請擇一啟動。

## 01　第一次啟動

1. **準備 Docker。** Mac 請依機型選擇 Apple 晶片或 Intel 版本。Windows 請依安裝程式完成 WSL 2 或適用的虛擬化設定，使用 Linux 容器。安裝後首次開啟 Docker Desktop，等引擎就緒。
2. **解壓縮到個人資料夾。** 使用 `TraceCase-Desktop.zip`，或從專案取得完整原始碼。Windows 請先選「全部解壓縮」。進入能同時看到 `compose.yaml`、`enterprise` 和 `scripts` 的資料夾，保留原本的目錄結構。
3. **雙擊啟動檔。** Mac 使用 `TraceCase.command`，Windows 使用 `TraceCase.cmd`。建置期間不要關閉終端機。若系統要求確認來源，先核對檔案與專案來源，請勿停用系統防護。
4. **等到就緒。** 終端機應顯示 `Gateway / PostgreSQL / Redis / MinIO OK`，接著確認兩個工作節點正在執行。瀏覽器會開啟文件中心。若沒有自動開啟，請點上方登入網址。

桌面版會一併建立 `tracecase-preview:local`。主機無須另裝 Microsoft Office 或 LibreOffice。正常啟動時可見 `LibreOffice preview OK`。轉檔服務使用內部 socket，不需要開放新連接埠。採用預建映像時，先在專案根目錄執行 `docker build -f ops/Preview -t tracecase-preview:local .`，再更新閘道與工作節點。未設定 `TRACECASE_PREVIEW_SOCKET` 的 Python 版保留 PDF 版面、圖片、表格和新版 Office 文字模式，舊版 Office、OpenDocument 與 RTF 依未解析文件處理。

## 02　登入與驗收

1. 首次啟動空白文件庫，直接在瀏覽器設定管理帳號與 12 至 128 字的密碼，按「建立並登入」。此入口隨即關閉。既有文件庫直接登入。
2. 進入左側「組織與權限」，按「新增部門」，例如財務部 `finance`。代碼可用英數、連字號及底線，日後可更改顯示名稱。
3. 按「新增成員」，填寫姓名、登入帳號、部門、角色和個別初始密碼。請分開交付密碼，請成員首次使用時在頁首變更密碼。
4. 可依下表建立一組驗收帳號。使用不同瀏覽器設定檔可並行驗收，分頁會共用同一個登入。

| 角色 | 範例帳號 | 適合驗收的操作 |
| --- | --- | --- |
| 一般成員 | FIN-17 | 上傳測試文件、指定同事共用或交辦主管、提交下載申請 |
| 一般成員 | FIN-18 | 從「與我共用」閱讀與留言，確認撤回後失效 |
| 部門主管 | MGR-02 | 回覆交辦、管理個人配額、極機密初審及下載簽核 |
| 資安人員 | SOC-04 | 管理公司與分級政策、查核隔離單、追蹤交付 |
| 獨立稽核 | AUD-01 | 極機密複審、獨立覆核案件或解除既有文件隔離 |

**各部門使用方式**　所有帳號都可在「我的文件」批次上傳。範例中 FIN-17、FIN-18、MGR-02 同屬財務部。可另建人資部 `hr` 並加入 HR-18 和 HR-MGR 以核對部門隔離。簽核人須與上傳人不同。主管若要送審自己的文件，須另有同部門主管。主管、資安、稽核分別按左側「部門簽核與政策」、「資安管理中心」、「稽核與放行」處理職務，按「我的文件」返回。

**調級驗收**　FIN-17 先選 L3 並上傳一份沒有敏感資料的純文字，再於文件右側「申請調整防禦等級」選 L2 並交給 MGR-02。主管從「部門簽核與政策 → 入庫審核」核准。更新文件清單後確認等級為 L2、版本號不變。另可指派 SOC-04 進行一般等級調整。

**極機密驗收**　用 FIN-17 選擇 L5 後上傳測試文字。FIN-18 看不到該單，SOC-04 僅能查核摘要。MGR-02 及 AUD-01 依序在「入庫審核」核准。FIN-17 更新文件清單後可見檔名，取回原檔仍須另行申請。桌面版以同一 MinIO 的不同儲存桶示範隔離。

**快速驗收**　用 FIN-17 上傳一份只含「差旅核銷需附發票」的 UTF-8 TXT，送出下載申請。登出後用 MGR-02 登入簽核，再用 FIN-17 登入下載。最後換 SOC-04 登入，確認交付紀錄中有文件版本、核准與回應完成事件。

**密碼管理**　一般使用者登入後可在頁首修改密碼。管理員在「組織與權限」選取成員，按「編輯」即可重設密碼或停用帳號。舊版 credentials.json 不再能登入，升級時請依原有帳號設定新密碼，文件會保留。密碼變更會撤銷該帳號的所有登入。JWT 有效 30 分鐘。

## 03　停止、再次啟動與更新

- **停止**　雙擊對應的 Stop 檔。這會停止本機 `tracecase` 專案的服務，包含已手動啟用的監控服務，並保留資料卷。關閉瀏覽器不會停止服務。
- **再次啟動**　使用同一部署資料夾和同一 Docker 引擎，雙擊原啟動檔。先前建立的文件與帳號密碼會繼續使用。已停止的監控服務需另行啟動。
- **更新**　先備份，停止服務，再更新原目錄的程式檔，保留 `data/stack.env`，已開啟防護時也要保留 `data/protected.env` 與 `data/protection/models`。若解壓到新資料夾，先將該設定檔安全地移至新目錄相同位置。使用預建映像的主機須先更新映像，其餘可由啟動器建置。
- **資料位置**　PostgreSQL（含帳號與密碼摘要）、MinIO、簽章金鑰分別使用 `tracecase_pgdata`、`tracecase_objects`、`tracecase_keys`。`data/stack.env` 是連線設定，不含文件本體。請保留三個資料卷與設定檔，另行保管簽章金鑰。完整復原程序見 `docs/recovery.md`。

> **請勿將刪除資料卷當成一般重新啟動。** 若看到已有資料卷但缺少設定檔，請找回原有的 `data/stack.env`。更換電腦或 Docker 引擎時，單純複製部署包和設定檔無法搬移文件。

### 已有帳密但缺少管理員

先確認是否已有管理員。升級保留原角色，現有帳號無法透過首次啟動頁面取得管理權。若舊庫從未建立管理員，由主機維護者在受管環境一次性建立獨立帳號。以下範例使用預設容器名稱，密碼採互動式輸入。

```sh
docker exec -it tracecase-gateway-1 python -m enterprise.passwords set TC-ADMIN --role admin --unit operations
```

已有管理員的文件庫，日常操作全部使用平台後台。原部門代碼會自動出現在篩選清單，選取後按「更名」即可補上部門名稱。原有的待審文件與已核准文件不會在升級時自動降級或放行。

### 升級舊版文件

從舊版單一儲存桶升級的桌面環境，先完整備份三個資料卷與連線設定，在維護時段停止使用者寫入。首次啟動新版後執行下列指令。第一行只驗證舊版物件，第二行才搬移。Windows 的 Docker Desktop 也可直接在 gateway 容器的 Exec 終端執行同一 Python 命令。

```sh
docker exec tracecase-gateway-1 python -m enterprise.migrate_storage
docker exec tracecase-gateway-1 python -m enterprise.migrate_storage --apply
```

工具核對舊版本長度與 SHA-256，依分級複製並完整讀回比對。確認資料庫已切換且舊鍵沒有版本引用後才刪除原物件。再執行第一行確認 legacy 為 0。若來源校驗失敗，請從備份核查原版本。正式環境多主機搬遷請依企業部署手冊執行。

## 04　終端機指令

在專案根目錄開啟終端機。Mac 用 Terminal，Windows 用 PowerShell。`start` 在背景啟動並檢查服務，不會開啟瀏覽器或設定密碼。`login` 需要互動式終端機。

| 操作 | macOS | Windows |
| --- | --- | --- |
| 啟動 | `./TraceCase.command start` | `.\TraceCase.cmd start` |
| 檢查 | `./TraceCase.command status` | `.\TraceCase.cmd status` |
| 設定密碼 | `./TraceCase.command login` | `.\TraceCase.cmd login` |
| 停止 | `./TraceCase.command stop` | `.\TraceCase.cmd stop` |

## 05　常見問題

| 情況 | 處理方式 |
| --- | --- |
| Mac 顯示權限不足 | 確認來源後，在根目錄執行 `chmod +x TraceCase.command Stop-TraceCase.command`，再雙擊。也能以 `sh ./TraceCase.command` 執行 |
| Windows 雙擊沒有開啟文件中心 | 確認已解壓縮並使用 `.cmd`。在 PowerShell 執行 `.\TraceCase.cmd start` 查看錯誤。檢查 Docker Desktop、Windows PowerShell 與 curl 是否可用 |
| 找不到 Docker 或引擎未就緒 | 開啟 Docker Desktop，確認使用本機 Linux 容器。執行 `docker compose version` 與 `docker info`，都成功後再試 |
| 8095 連接埠已占用 | 先查明是否已有文件中心。可用 `docker ps` 檢查容器。請勿直接停止不明服務 |
| 映像或套件下載失敗 | 確認網路、代理及公司套件來源設定，修復後再次啟動。若建置工具回報路徑問題，可改用短路徑如 `C:\TraceCase` |
| bootstrap 已退出 | 它負責建立物件桶。`Exited (0)` 代表初始化成功。非零退出時檢查 MinIO 和設定檔 |
| 服務檢查失敗 | 執行 `status`，確認 gateway、postgres、minio、redis 和兩個 worker 皆在執行。可在 Docker Desktop 查看失敗容器的 Logs。對外提供日誌前請移除敏感值 |
| 登入失敗 | 確認使用 8095，帳號區分大小寫。忘記密碼時由其他管理員在「組織與權限」重設。演練庫的身分無法直接在此登入 |

## 06　預設部署範圍

本機部署包含文件閘道、PostgreSQL、MinIO、Redis、兩個背景工作節點、Langflow lfx、文件檢測與資安防護中心。採單一組織，提供五個帳號範本與自訂部門。適合以合成資料驗收。管理本機 Docker 的人可以重設帳號密碼，請限制主機管理權限。

一鍵啟動提供規則 DLP、繁中 OCR、防護策略、異常評分與文件關聯圖。[啟用完整防護](protected-desktop.md)後，桌面啟動器會一併啟動 ClamAV、Presidio 和注入分類器，並確認主機 Ollama 的聊天及向量模型已就緒。只有基礎設定時可使用詞組搜尋及規則摘錄。企業 SSO、監控與鑑識工作台另行部署。

本機只開放 `127.0.0.1:8095`。這套設定不會自動接管其他員工的文件流量。正式部署請先閱讀專案內 docs/production.md，另需處理網路入口、TLS、身分管理、最小權限與異地備份。
