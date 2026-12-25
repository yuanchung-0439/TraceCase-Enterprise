# 第五階段「遷移上線」實作計畫

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把舊平台（8095）的文件安全搬到新平台，證明內容沒變、沒有人多看到任何東西；並讓新平台能備份、復原，達到容量目標後正式上線。

**Architecture:** Python 只讀舊資料庫，匯出一個自帶簽章的資料夾；C# 指令讀這個資料夾，寫入新平台，再獨立核對。備份分兩部分：PostgreSQL 持續封存 WAL，C# 指令複製物件。復原在全新的專案進行，不覆蓋現有資料。

**Tech Stack:** Python 3.11（`enterprise/`，SQLAlchemy）、C# / .NET 10、PostgreSQL 16 PITR、MinIO、Docker Compose

**Spec:** `docs/superpowers/specs/2026-12-24-enterprise-document-platform-redesign-design.md` §10、§12

## Global Constraints

- 驗收：每個版本的摘要一致。權限比對沒有任何人變多。實際完成一次復原。
- 舊文件移入擁有者的個人空間，不直接公開給部門。
- 版本、摘要、分級、檢測紀錄與事件全部帶入，舊事件標記來源。舊簽章公鑰另存，舊收據仍可驗證。
- 未完成的申請不遷移。本機帳號需重設密碼，單一登入帳號不受影響。
- 切換時舊系統改為唯讀並保留，核對未通過就切回。
- RPO 15 分鐘、RTO 4 小時。清單與權限查詢 P95 < 500 ms（500 萬份文件），10 MB 以下檢測 P95 < 60 秒。
- 匯出永遠不寫入舊資料庫。測試只用自己產生的資料，**不開啟使用者的 `data/` 或既有的 Docker volume**。
- 稽核鏈會忽略比鏈尾早一小時以上的事件，所以匯入的舊事件以匯入時間為 `At`，原始時間放在 `Detail`。

## 決定

| 項目 | 處理 |
| --- | --- |
| 舊的分享 | 不帶入。舊分享只對某一版有效，新分享會涵蓋之後的版本，帶入等於放寬。列在報告裡，由擁有者重新分享 |
| L5、資安隔離中的文件 | 不帶入，留在唯讀的舊平台。新平台不收 L5，也不能替資安人員解除隔離。列在報告裡 |
| 舊角色 | `manager` 成為部門主管。`analyst`、`reviewer`、`admin` 不自動取得平台職責，列在報告裡由平台管理員指派 |
| 同名帳號、同代碼部門 | 兩邊都有時停下來列出，確認是同一人或同一部門後加 `--join-existing` 才繼續 |
| 資料夾、回收桶、鎖定 | 資料夾照搬，回收桶照搬，鎖定的文件成為「已封存」 |
| 標籤、對話、流程、模型索引 | 不帶入，留在舊平台查閱。報告列出數量 |

## Review Focus

1. 匯入到一半中斷：再跑一次要接著做，不產生兩份。
2. 舊帳號 `wang` 和新平台原有的 `wang` 不是同一人：文件不可落入別人的空間。
3. 匯出資料夾被改過（一個檔案的一個位元組、一行清單、多一個 `../` 檔名）：拒絕，並說出是哪一個。
4. 備份進行中有檔案被搬移或刪除：復原後要說得出缺了哪些，不可靜靜少掉。
5. 銷毀過的文件：備份過期後真的消失，復原最近的備份不會讓它回來。

---

### Task 1: 舊平台唯讀與匯出

**Files:** Create `enterprise/export.py`；Modify `enterprise/server.py`；Test `tests/test_export.py`

**Interfaces — Produces:** 資料夾格式 `tracecase-export/1`：
- `manifest.json`：`enterprise.seal.sign({schema, at, last_event, counts, files: {name: sha256}}, key)`
- `people.jsonl` `{login,name,unit,role,active,subject}`（`subject` 只有單一登入帳號有，值為 `{issuer, sub}`）、`departments.jsonl` `{code,name}`
- `documents.jsonl` `{id,owner,name,folder,locked,trashed,version,readers,versions:[{number,sha256,size,level,findings,opaque,at}]}`，`readers` 是舊平台目前真的讀得到的帳號
- `events.jsonl` 舊事件原樣，加上 `log: "documents"|"organization"`；`receipts.jsonl` 已簽章的案件與收件收據；`signing.pub`
- `skipped.jsonl` `{id,owner,name,why:"L5"|"held"|"unreadable"}`；`left.json` 未帶入項目的數量
- `files/{sha256}`：內容，相同內容只存一份

- [ ] 測試 `test_read_only_refuses_changes`：`TRACECASE_READ_ONLY=1` 時，`POST /api/documents` 回 503 與「平台已改為唯讀」，`POST /api/auth/login`、`/api/auth/logout` 與 GET 照常
- [ ] 測試 `test_export_keeps_every_version`：兩人、三版、一個 8 MiB 以上分塊檔、一份 L5、一份隔離、一份回收；每個檔案重算摘要相符，`skipped` 為 L5 和隔離兩份，舊資料庫檔案的 SHA-256 前後相同（SQLite）
- [ ] 測試 `test_unreadable_version_is_named`：刪掉一個分塊，該文件列在 `skipped`，結束碼 1
- [ ] 實作 `python -m enterprise.export DIR --key signing.key [--directory accounts.json]`；資料庫以唯讀交易開啟；沒有設定唯讀模式時印出警告
- [ ] 舊平台 126 項測試仍通過 → Commit

### Task 2: 匯入與核對

**Files:** Create `src/TraceCase.Core/Import/{Package,Importer,ImportCheck}.cs`、migration `Imports`；Modify `Commands.cs`、`client/events.ts`；Test `tests/TraceCase.Tests/ImportTests.cs`

**Interfaces — Consumes:** Task 1 的資料夾格式。**Produces:** `imported(kind text, old_id text, new_id uuid, package text, primary key(kind, old_id))`；指令 `import DIR --key signing.pub --actor LOGIN [--dry-run] [--join-existing]` 與 `import-check DIR --key signing.pub --report FILE`

- [ ] 測試：`Everything_arrives_with_the_same_digest`、`Running_again_adds_nothing`、`A_stopped_import_goes_on`、`An_altered_package_is_refused`（檔案、清單、`../` 三種）、`The_same_login_needs_a_word`、`Nobody_sees_more`（刻意加一筆分享，`import-check` 要指出是誰、哪一份）、`Old_events_keep_their_time_and_the_chain_stays_whole`、`Local_accounts_cannot_sign_in_until_reset`、`A_dry_run_changes_nothing`
- [ ] 實作。每份文件一個交易：先寫檔案並比對摘要，再寫資料列與 `imported`。非 `opaque` 的版本排入 `Preview`（背景優先順序）
- [ ] `import-check` 重新讀取物件儲存中的每個版本計算摘要，並用 `AccessPolicy.Visible` 逐人列出看得到的匯入文件，和 `readers` 比對。任何不符結束碼 1
- [ ] 舊收據、公鑰存入 `tracecase-audit` 的 `imported/{package}/`；`python -m enterprise.seal` 仍能驗證
- [ ] Commit

### Task 3: 備份與復原

**Files:** Create `src/TraceCase.Core/Storage/Backup.cs`、`deploy/backup.sh`、`deploy/restore.sh`；Modify `deploy/compose.yaml`、`deploy/up.sh`、`Commands.cs`；Test `BackupTests.cs`、`tests/recovery.sh`、`tests/recovery.cjs`

**Interfaces — Produces:** 備份資料夾 `BACKUP_DIR`：`wal/`、`base/{時間}/`、`objects/{bucket}/{key}`、`gone/{日期}/…`、`last.json {startedAt, finishedAt, objects, bytes}`；指令 `backup-objects DIR`、`restore-objects DIR`、`check-storage`

- [ ] 測試：第二次備份只複製新檔案；從來源消失的檔案移到 `gone`，滿 `BackupDays` 才刪除；`check-storage` 列出資料庫指到卻不存在或摘要不符的檔案；稽核摘要復原後仍有鎖定期
- [ ] compose 的 `backup` profile：PostgreSQL `archive_mode=on`、`archive_timeout=300`；每 10 分鐘複製一次物件；每日一份基礎備份並清掉過期的 WAL
- [ ] `restore.sh 備份資料夾` 只在該專案沒有資料庫 volume 時執行，復原到最後一次完整物件備份的開始時間，最後執行 `check-storage` 與 `verify-audit`
- [ ] `tests/recovery.sh`：啟動、放入文件與簽核、備份、再改動、整套刪除（只刪自己的專案）、復原、登入並逐一比對摘要，印出實際 RPO 與 RTO
- [ ] Commit

### Task 4: 上線設定與單一登入

**Files:** Modify `Access.cs`、`ExternalEndpoints.cs`、`deploy/compose.yaml`、`deploy/up.sh`；Create `docs/go-live.md`；Test `ConfirmTests.cs`、`tests/oidc.cjs`

- [ ] 測試：設定 `PublicUrl` 後，OIDC 的 `redirect_uri` 使用它的主機與 https，不受 `Host` 標頭影響
- [ ] 以本機的測試身分服務走完登入、再次確認與停用帳號
- [ ] 指令 `check-config`：列出不可上線的設定（測試憑證、沒有 HTTPS、沒有防毒、沒有備份、少於兩位資安或稽核人員、共用儲存帳號），有任何一項結束碼 1
- [ ] `docs/go-live.md`：切換步驟、核對、切回、舊平台保留與退場
- [ ] Commit

### Task 5: 容量測試

**Files:** Create `tests/TraceCase.Tests/CapacityTests.cs`、`tests/inspection-load.cjs`；Modify `docs/performance/README.md`；Create `docs/performance/capacity-5m.json`

- [ ] `CAPACITY_DOCUMENTS=5000000` 時建立 5,000 人、500 萬份文件、1,000 萬筆事件；沒設定時用小資料量確認測試本身可用
- [ ] 量測部門清單、全部文件、首頁、待辦、文件頁、權限判斷、保存清單、每分鐘背景工作，單人與 50 個並行請求（500 人在線，每人約 10 秒一次），P95 < 500 ms；超過的加索引或改寫查詢後重測
- [ ] 10 MB 以下檔案，10 人同時上傳共 60 份，檢測 P95 < 60 秒
- [ ] 每日完整核對 1,000 萬筆事件的時間寫進報告 → Commit

### Task 6: 遷移演練與收尾

**Files:** Create `tests/migration.sh`；Modify `.github/workflows/test.yml`、`docs/platform.md`、`README.md`

- [ ] `tests/migration.sh`：以舊平台自己的示範資料啟動一個臨時副本，加入多版本與分享，切成唯讀，匯出，匯入到臨時的新平台，核對，再故意改壞一份確認核對會失敗，最後把舊平台切回可寫
- [ ] 全部測試、瀏覽器流程、停機與復原演練通過 → Commit → 獨立審查與一次修正
