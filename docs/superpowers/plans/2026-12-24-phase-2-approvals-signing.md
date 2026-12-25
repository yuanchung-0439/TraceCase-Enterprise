# 第二階段：簽核與簽章 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 制度與公告能送審、會簽、蓋上公司數位簽章後生效；L4 下載、調降分級與對外分享改由同一套簽核處理，所有待辦集中在一個地方。

**Architecture:** C# 核心新增 `Approvals` 與 `Signing` 兩個模組，簽核狀態、金鑰與時間戳都在這裡。Python 引擎新增三種工作：轉成定稿 PDF、預留簽章位置、獨立驗章。C# 自行計算摘要並產生簽章，Python 不接觸金鑰，也不決定簽什麼。

**Tech Stack:** 沿用第一階段，新增 `System.Security.Cryptography.Pkcs`、MailKit、pyHanko（只在引擎）。驗收工具：poppler `pdfsig`、OpenSSL 3。

**Spec:** [重新設計方案](../specs/2026-12-24-enterprise-document-platform-redesign-design.md)（已確認）。本計畫涵蓋第 12 節的階段 2，主要依據 6.1、6.2、7.3、7.4、第 8 節與第 10 節。

## Global Constraints

- 沿用[第一階段計畫](2026-12-24-phase-1-document-spaces.md)的 Global Constraints，下列為新增。
- NuGet：`System.Security.Cryptography.Pkcs` `10.0.16`、MailKit `5.2.0`。Python：`pyHanko[opentype]==0.38.2`。字型用引擎映像內的 `fonts-noto-cjk`，不把字型檔放進儲存庫。
- 簽核規則只寫在 `Core/Approvals`，權限規則仍只寫在 `Core/Access`。
- 簽章私鑰不得匯出、不得寫入日誌、不得傳給引擎。程式只透過 .NET 的 `RSA.SignHash` 使用金鑰。
- 簽章格式為 PAdES B-T：`ETSI.CAdES.detached`、SHA-256、RSA 3072 以上、含 `signing-certificate-v2` 與 RFC 3161 時間戳。CMS 不含 `signing-time` 屬性。
- 不能核准自己送的案件，同一人不能佔兩個關卡，代理人不能是申請人。
- 核准需要 5 分鐘內的再次驗證。退回與撤回不需要。
- 時間到期以資料庫紀錄判斷，不依賴排程準時執行。
- 鎖定順序固定為文件、簽核案、工作，避免互相等待。
- 郵件只寫案件編號與連結，不含檔名、部門或申請理由。
- 工作日為週一至週五，不含國定假日的判斷。
- 在新分支 `claude/phase-2-approvals-signing` 實作，以第一階段分支為基底，另開 PR。不把第二階段的程式推到第一階段的 PR。
- 第一階段的 122 項 C#、151 項 Python、11 項前端測試與 14 段瀏覽器流程持續通過。

## 事前驗證（2026-12-24 已完成）

整個階段風險最高的是「不讓 Python 接觸私鑰，仍能產生有效的 PDF 簽章」，因此先用拋棄式程式實測：

| 檢查 | 結果 |
| --- | --- |
| C# `SignedCms` 搭配只實作 `SignHash` 的模擬遠端金鑰，簽署 PDF 並加 RFC 3161 時間戳 | 成功，每次簽章只呼叫金鑰一次 |
| `pdfsig` 26.10 | `Signature is Valid`、`Certificate is Trusted`、`Total document signed` |
| OpenSSL 3.6 `cms -verify`，另加 `-cades` | 兩者都成功 |
| 改動一個位元組 | 兩套工具都判定失敗 |
| CMS 大小 | 約 4.6 KB。預留 16 KB |

尚未驗證，由任務 5 的第一步先確認：pyHanko 能以增量方式加一頁，並用 `fonts-noto-cjk` 顯示中文。

## Review Focus

1. **申請人自己就是主管，或部門只有一位主管**：往上一層部門找。找不到就在送出前說明缺少誰，不可產生沒人能簽的案件。→ 任務 2
2. **簽核人在等待期間離職或被停用**：案件不可無聲卡住，要通知文管並可改派。→ 任務 2、3
3. **或簽時兩人同時核准，或同一人連按兩次**：只算一次，案件只往前一關。→ 任務 2
4. **時間戳或金鑰服務中斷數小時**：案件停在「待簽章」，恢復後自動完成，不可先顯示生效，也不可重複生效。→ 任務 6
5. **使用者上傳的 PDF 已有別人的簽章**：公司簽章要用增量方式加在後面，原本的簽章仍然有效。→ 任務 5、6

## 與方案的細節差異

| 方案 | 本計畫 | 原因 |
| --- | --- | --- |
| Python 把簽章放進 PDF（7.3） | Python 只預留位置，C# 填入簽章值，Python 再獨立驗章 | C# 核對的正是自己簽的內容，不必採信引擎回報的摘要 |
| Redis 轉送即時通知（第 4 節） | 用 PostgreSQL `LISTEN/NOTIFY` | 效果相同，少一套服務要維護。通知數量大到影響資料庫時再換 |
| 流程畫布留給有條件分支的情境（第 8 節） | 本階段只有表單。關卡可設「分級達到」或「金額達到」才需要 | 兩種條件已涵蓋第 7.3 節列出的分支依據。有更複雜的需求再改造畫布 |
| 簽核人看到的預覽 | 受控文件的簽核人看到未遮罩的定稿頁面 | 簽核人必須看到完整內容才能負責。每頁都留紀錄 |

## 本階段的邊界

- **L5 收件仍不開放。** 方案第 9 節要求 L5 用每版本獨立金鑰加密，並由 KMS 保管。公司選定 KMS 前做不到，提早開放會降低保護。雙人盲審隨 L5 一起在第四階段提供。
- **個人憑證（S3）與長期驗證（B-LT、B-LTA）**在第四階段。B-T 簽章在憑證到期後需要補上驗證資料，封存功能會處理。
- **銷毀、分級政策變更**的簽核在第四階段與該功能一起加入，沿用同一套引擎。
- **S1 與 S2 不主張電子簽章法第 6 條的本人推定。** 簽核頁會載明這一點。法規適用仍需法務確認。

## 狀態與規則

**版本的發布狀態**（與安全狀態分開）：`Draft → InReview → Approved → Effective → Retired`。退回或撤回時由 `InReview` 回到 `Draft`。封存與銷毀在第四階段。

**文件類型**決定是否受控：
1. 沒有類型的文件維持第一階段的行為，不受本節影響。
2. 受控文件有生效版時，檢視者只看到生效版，編輯者看到全部。
3. 受控文件還沒有任何生效版時，只有編輯者以上看得到。
4. 審核中不可上傳新版、改名、搬移、刪除或變更類型，回 409 `in_review`，並說明可先撤回。
5. 新版生效時，舊生效版在同一筆交易改為 `Retired`。

**簽核案狀態**：`Preparing → Open → Signing → Done`，另有 `Returned`、`Withdrawn`、`Failed`。S1 案件由 `Open` 直接到 `Done`。

- `Preparing` 只用於發布：等引擎產生定稿，完成後才通知第一關。其他用途沒有定稿，簽核人看一般預覽。
- S1 文件無法轉成 PDF 時仍可送審，簽核人看一般預覽，畫面註明「沒有定稿」。S2 則拒絕送審。
- `Failed` 時版本維持 `InReview`。平台管理員排除原因後可重試簽章，不需要重新簽核。申請人也可以撤回。
- **加簽**是在目前關卡增加一位必須核准的人，或簽關卡也一樣。**轉派**是由另一人取代自己的位置。

**誰能看到案件**：申請人、關卡上的人與其當日有效代理人、該文件的編輯者、文管職責（只看得到案件資料，看不到內容）。其他人一律 404。

**限時閱讀**：輪到的簽核人對該版本有檢視權，案件離開該關卡就失效。發布案件另可看未遮罩的定稿頁面，每頁都寫入稽核。

**找簽核人**，送審當下解析並固定：

| 設定 | 解析方式 |
| --- | --- |
| 直屬主管 | 申請人主要職務部門的主管。申請人自己是主管時，找上層部門 |
| 部門主管 | 文件所屬部門空間的部門主管。專案或全公司空間則為空間管理者 |
| 指定職責 | 具有該平台職責的使用中人員，任一人即可 |
| 指定人員 | 該人員 |

排除申請人與已在前面關卡的人。排除後沒有人時，兩種主管設定往上層部門找，仍沒有就回 422 `no_approver` 並指出是哪一關。

**預設流程**（管理頁可修改）：

| 用途 | 關卡 | 簽章 |
| --- | --- | --- |
| 發布制度 | 直屬主管 → 稽核 | S2 |
| 發布公告 | 直屬主管 | S2 |
| 發布內部表單 | 直屬主管 | S1 |
| L4 下載 | 直屬主管 | S1 |
| 調降分級 | 直屬主管 → 資安 | S1 |
| 對外分享 L2 | 部門主管 | S1 |
| 對外分享 L3 | 部門主管 → 資安 | S1 |

## File Structure

```text
src/TraceCase.Core/
  Approvals/    Approval Step Seat Decision Route RouteResolver ApprovalService
                Delegation Outcomes（核准後執行什麼）Overdue
  Documents/    DocumentType Lifecycle DownloadPass Relocation（加入現有資料夾）
  Signing/      Rendition CompanySigner SignatureKeys TimestampClient SealOutcome
  Notices/      Notice NoticeFeed MailOutbox
  Sharing/      ExternalLink ExternalLinkService
src/TraceCase.Api/Endpoints/
                ApprovalEndpoints RouteEndpoints NoticeEndpoints ExternalEndpoints
engine/         render.py seal.py verify.py
client/pages/   Approvals.tsx Approval.tsx Routes.tsx External.tsx
deploy/         dev-signing.sh dev-tsa/（只供評估）
tests/          TraceCase.Tests 每個模組一個檔案；approvals.cjs；signing.sh
```

---

### Task 1: 文件類型、發布狀態與讀者看到的版本

**Files:**
- Create: `src/TraceCase.Core/Documents/{DocumentType,Lifecycle}.cs`、`tests/TraceCase.Tests/LifecycleTests.cs`
- Modify: `Documents/{Document,DocumentService,UploadService}.cs`、`Access/AccessPolicy.cs`、`TraceDb.cs`、`Endpoints/{DocumentEndpoints,AdminEndpoints}.cs`

**Interfaces:**
- Consumes: `AccessPolicy.Visible`、`AccessPolicy.Versions`、`AccessPolicy.Demand`
- Produces:
  - `enum SignatureLevel { S1 = 1, S2 }`
  - `DocumentType { Guid Id; string Name; SignatureLevel Signature; bool Active }`。有類型即為受控
  - `enum Stage { Draft, InReview, Approved, Effective, Retired }`
  - `Version` 新增 `Stage Stage`、`DateOnly? EffectiveOn`。`Document` 新增 `Guid? TypeId`、`int? EffectiveVersion`
  - `Lifecycle.Move(Version version, Stage to)`：唯一能改 `Stage` 的地方，不合法的轉換丟 `Fault("bad_stage", …, 409)`
  - `Lifecycle.DemandEditable(Guid documentId)`：有 `InReview` 版本時丟 `Fault("in_review", …, 409)`
  - 端點：`GET /api/document-types`、`POST|PATCH /api/admin/document-types`（文管職責）、`DocumentChange` 新增 `TypeId`

- [ ] **Step 1: 寫失敗測試**

```csharp
[Theory] Stage_moves_only_along_the_diagram(Stage from, Stage to, bool allowed);  // 25 種組合全列
Viewer_of_a_controlled_document_reads_only_the_effective_version();  // v1 生效、v2 草稿：檢視者只見 v1，編輯者見兩版
Controlled_document_without_an_effective_version_is_404_for_viewers();
Plain_documents_behave_as_before();                                  // 沒有類型：檢視者看到最新可用版
Lists_search_and_opening_agree_about_controlled_documents();         // Visible 與 Demand 逐一比對
[Theory] Changes_during_review_are_refused(string change);           // 新版、改名、搬移、刪除、換類型：409 in_review
Setting_a_type_needs_edit_rights();
```

- [ ] **Step 2: 執行並確認失敗**：`dotnet test --filter-class "*LifecycleTests"`
- [ ] **Step 3: 實作**。讀者規則加在 `Reaches` 與 `Versions`，不另寫查詢。migration 將既有版本設為 `Draft`，並建立制度、公告、內部表單三個類型。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(documents): give controlled documents a publishing lifecycle`

### Task 2: 簽核引擎與再次驗證

**Files:**
- Create: `src/TraceCase.Core/Approvals/{Approval,Route,RouteResolver,ApprovalService,Delegation,Outcomes}.cs`、`src/TraceCase.Api/Endpoints/{ApprovalEndpoints,RouteEndpoints}.cs`、`tests/TraceCase.Tests/{RouteTests,ApprovalTests,ConfirmTests}.cs`
- Modify: `Directory/{Session,SignIn}.cs`、`Access.cs`（OIDC 再次驗證）、`Access/AccessPolicy.cs`（限時閱讀）、`TraceDb.cs`

**Interfaces:**
- Consumes: `Lifecycle.Move`、`AccessPolicy.Demand`、`AuditLog.Append`
- Produces:
  - `enum ApprovalKind { Publish, Download, LowerLevel, External }`、`enum ApprovalState { Preparing, Open, Signing, Done, Returned, Withdrawn, Failed }`
  - `Approval { Guid Id; long Number; ApprovalKind Kind; Guid DocumentId; Guid VersionId; string Sha256; Guid RequesterId; string Reason; decimal? Amount; JsonDocument? Terms; ApprovalState State; int CurrentStep; DateTimeOffset? DueAt }`
  - `ApprovalStep { Guid Id; Guid ApprovalId; int Order; string Name; StepMode Mode; int DueDays }`，`enum StepMode { All, Any }`
  - `Seat { Guid Id; Guid StepId; Guid PersonId; Guid? AddedById; Guid? ReplacedById }`
  - `Decision { Guid Id; Guid SeatId; Guid PersonId; Guid? OnBehalfOfId; Verdict Verdict; string? Comment; string Sha256; DateTimeOffset At }`：只能新增，與 `audit_events` 使用同樣的觸發器
  - `Route { Guid Id; ApprovalKind Kind; Guid? TypeId; Level? Level; List<RouteStep> Steps }`、`RouteStep { int Order; string Name; StepMode Mode; Who Who; Guid? PersonId; Duty? Duty; Level? FromLevel; decimal? FromAmount; int DueDays }`、`enum Who { RequesterManager, DepartmentManager, Duty, Person }`
  - `Delegation { Guid PersonId; Guid DelegateId; DateOnly From; DateOnly To }`
  - `SubmitInput(ApprovalKind Kind, Guid VersionId, string Reason, decimal? Amount, JsonElement? Terms)`
  - `ApprovalService.Submit(Guid actor, SubmitInput input): Task<Approval>`、`.Approve(Actor actor, Guid id, string? comment)`、`.Return(Guid actor, Guid id, int? toStep, string comment)`、`.Withdraw(Guid actor, Guid id)`、`.Transfer(Guid actor, Guid id, Guid to, string comment)`、`.AddSigner(Guid actor, Guid id, Guid person)`、`.Reassign(Guid actor, Guid seatId, Guid to, string note)`、`.Retry(Guid actor, Guid id)`
  - `interface IApprovalOutcome { ApprovalKind Kind; Task Check(Approval a); Task Apply(Approval a); }`：`Check` 在送出與核准時執行，`Apply` 與最後一次核准同一交易。四種用途各一個實作
  - `SignIn.Confirm(Actor actor, string password)`、`Session.ConfirmedAt`、`Actor.Confirmed`。超過 5 分鐘時核准丟 `Fault("confirm_required", …, 403)`
  - 端點：`POST /api/approvals`、`GET /api/approvals/{id}`、`POST /api/approvals/{id}/{approve|return|withdraw|transfer|add}`、`POST /api/admin/seats/{id}/reassign`、`POST /api/admin/approvals/{id}/retry`、`GET|PUT /api/admin/routes`、`GET|PUT /api/me/delegations`、`POST /api/auth/confirm`、`GET /api/auth/external/confirm`、`GET /api/approvals/preview-route`（送出前顯示會經過誰）

- [ ] **Step 1: 寫失敗測試**

```csharp
// RouteTests
Manager_who_submits_goes_to_the_parent_department();
Missing_approver_is_refused_before_submission();        // 422 no_approver，detail 含關卡名稱，資料庫沒有案件
Same_person_never_sits_in_two_steps();
Step_with_a_level_or_amount_condition_is_skipped_below_it();   // 界線值本身需要該關卡
Route_is_frozen_when_the_organization_changes();
Preview_route_matches_the_submitted_route();
// ApprovalTests
All_mode_waits_for_everyone();  Any_mode_moves_on_after_one();
Two_people_approving_at_once_move_the_case_one_step();   // 50 次並行，每次只前進一關
Approving_twice_counts_once();
Requester_cannot_approve_even_as_a_delegate();           // 403 self_approval
Delegate_works_only_inside_the_dates_and_is_recorded();  // 決定紀錄含 OnBehalfOfId
Changed_digest_voids_the_case();                         // 409 content_changed
Return_to_an_earlier_step_reopens_only_later_seats();
Return_to_requester_and_withdraw_put_the_version_back_to_draft();
Transfer_and_added_signer_follow_the_same_rules();       // 不能是申請人、不能重複
Added_signer_is_required_even_in_any_mode();
Disabled_signer_can_be_replaced_by_records_staff();
Someone_else_gets_404();  Signer_loses_reading_when_the_step_ends();
Decisions_cannot_be_changed_or_deleted();
// ConfirmTests
Approving_needs_a_confirmation_within_5_minutes();       // 4:59 可以，5:00 回 403 confirm_required
Confirmation_belongs_to_one_session();
Wrong_confirmation_counts_toward_the_lockout();
External_confirmation_needs_the_same_person_and_a_fresh_sign_in();  // auth_time 過舊或 subject 不同都拒絕
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。每個操作先 `for update` 鎖定文件，再鎖簽核案。`Number` 用資料庫序號，畫面顯示為 `簽核 2026-000123`。OIDC 再次驗證帶 `prompt=login` 與 `max_age=0`，並核對 `auth_time`。限時閱讀在 `AccessPolicy.Reaches` 加入第三個來源，並讓 `Versions` 只放行案件指定的版本。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(approvals): route every decision through one engine`

### Task 3: 待辦匣、通知與逾時

**Files:**
- Create: `src/TraceCase.Core/Notices/{Notice,NoticeFeed,MailOutbox}.cs`、`src/TraceCase.Core/Approvals/Overdue.cs`、`src/TraceCase.Api/Endpoints/NoticeEndpoints.cs`、`tests/TraceCase.Tests/{InboxTests,NoticeTests}.cs`
- Modify: `Directory/{Person,Organization}.cs`（`Email`、`MailMode`）、`Jobs/JobRunner.cs`、`deploy/proxy.conf`（事件串流關閉緩衝）

**Interfaces:**
- Consumes: `Approval`、`Seat`、`InspectionOutcome.Reviewed`（人工查核）
- Produces:
  - `Notice { Guid Id; Guid PersonId; NoticeKind Kind; Guid? ApprovalId; Guid? DocumentId; DateTimeOffset At; DateTimeOffset? ReadAt; DateTimeOffset? MailedAt }`，`enum NoticeKind { YourTurn, Returned, Finished, Overdue, Stuck, Expiring }`
  - `Notices.Tell(Guid personId, NoticeKind kind, Guid? approvalId = null, Guid? documentId = null)`：與呼叫者同一交易
  - `enum MailMode { Immediate, Daily, Off }`，預設 `Immediate`
  - `Overdue.Run()`：由 `InternalRunner` 定期呼叫。逾期提醒簽核人，再過一個工作日通知其上層主管與文管
  - 端點：`GET /api/inbox?view=waiting|sent|finished`、`GET /api/notices`、`POST /api/notices/read`、`GET /api/events`（`text/event-stream`，只送「有更新」，不送內容）
  - `InboxItem(Guid Id, string Number, InboxKind Kind, string DocumentName, string Requester, string StepName, DateTimeOffset? DueAt, bool OnBehalf)`。人工查核也列在 `waiting`

- [ ] **Step 1: 寫失敗測試**

```csharp
Inbox_lists_only_what_this_person_can_act_on_now();
Inspection_reviews_appear_in_the_same_inbox();
Delegate_sees_the_items_and_the_original_person_keeps_them();
Notice_reaches_a_browser_on_the_other_api();             // A 送審，B 的事件串流 2 秒內收到
Notice_is_not_sent_when_the_change_rolls_back();
Overdue_reminds_once_then_escalates_once();              // 排程重跑不重複通知
Disabled_signer_raises_a_stuck_notice();
Mail_contains_no_names_or_reasons();                     // 內文只有編號、連結與固定文字
Mail_retries_and_does_not_block_approvals();             // SMTP 停擺時簽核照常完成
Daily_mode_sends_one_message();
Two_apis_never_send_the_same_mail_twice();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。事件串流以 `LISTEN notices` 收到人員代碼後轉送。瀏覽器重新連線時重抓清單，因此遺失事件不影響正確性。沒有設定 `Mail:Host` 時不寄信，站內通知照常。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(notices): gather every waiting item and tell people in time`

### Task 4: 新畫面設計稿（需要你確認）

可在任務 1 至 3 進行時同時開始，任務 10 要等這一項確認。

**Files:**
- Modify: 既有的[介面設計稿](https://claude.ai/artifact/Ca7mrN5HtnScfpsWLnDQFj)，沿用已確認的「青玉明亮」顏色、楷體標題與元件

- [ ] **Step 1: 畫出以下畫面**

| 分類 | 畫面 |
| --- | --- |
| 簽核 | 待我簽、我送出的、已完成、簽核頁（完整文件、只看差異）、再次驗證、退回、轉派與加簽 |
| 文件 | 草稿的「送審」、審核中、待簽章、已核准待生效、生效中與下一版草稿、簽核分頁、下載已簽章 PDF |
| 申請 | 送審對話框（含會經過誰）、申請下載、申請調降分級、申請對外分享 |
| 對外 | 收件人開啟連結、連結失效 |
| 管理 | 文件類型、簽核流程表單、無法處理的案件 |
| 個人 | 通知、代理人、郵件設定 |
| 手機 | 待我簽、簽核頁 |

- [ ] **Step 2: 檢查**：沒有內容超出畫面、對比至少 4.5:1、連結都有對應畫面。
- [ ] **Step 3: 交給使用者確認。** 未確認前不寫介面程式。

### Task 5: 引擎的定稿、預留簽章與驗章

**Files:**
- Create: `engine/{render,seal,verify}.py`、`tests/test_signing.py`、`contracts/examples/{claim,done}-{render,seal,verify}.json`
- Modify: `engine/{worker.py,requirements.txt}`、`contracts/job.schema.json`、`deploy/Engine.Dockerfile`（`fonts-noto-cjk`）、`tests/TraceCase.Tests/ContractTests.cs`

**Interfaces:**
- Consumes: `engine/office.py request()`、`engine/worker.py` 的租約與雜湊核對
- Produces（工作契約，`Schema` 升為 2）：
  - `render`：輸入版本原檔，另可帶上一個生效版。輸出 `rendition.pdf`、`pages/{n}`、`diff.json`。回報 `{pages, signatures, changes}`，或 `{notice}` 表示無法轉成 PDF
  - `seal`：輸入定稿 PDF 與 `stamp {title, number, version, sourceSha256, lines[], notice?}`。輸出 `prepared.pdf`，回報 `{before, after, length}`，即簽章位置前後的位移
  - `verify`：輸入已簽章 PDF 與信任根憑證。回報 `{valid, trusted, wholeFile, timestamp, signer, earlierSignaturesValid}`
  - `PUT /internal/jobs/{id}/output/{name}`：只接受該工作種類列出的名稱，PDF 上限 40 MB

- [ ] **Step 1: 先確認未驗證的假設**：用 pyHanko 對 `tests` 內的範例 PDF 增量加上一頁中文簽核頁，並在 `tracecase-engine` 映像內轉成圖片親眼檢查。若 `GlyphAccumulatorFactory` 不接受 `.ttc`，改由 `ops/office_preview.py` 產生簽核頁，再以增量方式匯入。
- [ ] **Step 2: 寫失敗測試**

```python
test_prepared_file_starts_with_the_approved_bytes()      # prepared[:len(rendition)] == rendition
test_only_the_reserved_space_is_outside_the_signed_range()
test_signature_page_shows_chinese_names_and_the_source_digest()   # 以 pypdfium2 取回文字比對
test_existing_signature_stays_valid_after_a_second_one()
test_encrypted_or_xfa_pdf_is_reported_as_not_printable()
test_verify_rejects_one_changed_byte_an_added_page_and_an_unknown_root()
test_diff_lists_changed_paragraphs_only()
test_over_100_pages_is_reported_not_cut()
test_job_never_receives_a_key_or_url_outside_the_core()
```

- [ ] **Step 3: 執行並確認失敗**：`python -m unittest test_signing`
- [ ] **Step 4: 實作**。原檔沒有簽章時用認證簽章，設 `MDPPerm.NO_CHANGES`。已有簽章時改用一般簽章，因為認證簽章必須是第一個。差異用標準函式庫 `difflib` 逐段比較。
- [ ] **Step 5: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 6: Commit** `feat(engine): render, prepare and independently verify signed PDFs`

### Task 6: 公司簽章與時間戳

**Files:**
- Create: `src/TraceCase.Core/Signing/{Rendition,CompanySigner,SignatureKeys,TimestampClient,SealOutcome}.cs`、`tests/TraceCase.Tests/SigningTests.cs`、`deploy/dev-tsa/{Dockerfile,tsa.py}`、`deploy/dev-signing.sh`、`tests/signing.sh`
- Modify: `Jobs/{Job,JobQueue,JobRunner,Contract}.cs`、`Endpoints/InternalEndpoints.cs`、`.github/workflows/test.yml`（安裝 `poppler-utils`、`libnss3-tools`）

**Interfaces:**
- Consumes: 任務 5 的 `render`、`seal`、`verify`；`ApprovalState.Signing`
- Produces:
  - `JobKind` 新增 `Render, Seal, Sign, Verify, Relocate`。`Job` 新增 `Guid? ApprovalId`。`Sign` 與 `Relocate` 在 C# 執行
  - `Rendition { Guid Id; Guid ApprovalId; Guid VersionId; string Sha256; int Pages; string ObjectKey; string? SignedKey; string? SignedSha256; DateTimeOffset? SignedAt; string? CertificateThumbprint }`
  - `CompanySigner.Sign(byte[] prepared, SealRange range, byte[] approved): Task<byte[]>`
  - `SignatureKeys.Current(): (X509Certificate2 Certificate, RSA Key, X509Certificate2[] Chain)`。本階段讀取 `Signing:Pkcs12Path`。接 KMS 時換成廠商的 `RSA` 子類別，其他程式不變
  - `TimestampClient.Stamp(SignerInfo signer): Task<byte[]>`，設定 `Signing:TimestampUrl`
  - 端點：`GET /api/approvals/{id}/pages/{n}`（簽核人看定稿）、`GET /api/approvals/{id}/diff`、`POST /api/versions/{id}/signed`（下載已簽章 PDF，沿用該版本的下載規則）

**C# 簽章前必須全部成立，任一項不符即停止並通知平台管理員：**
1. `approved` 的 SHA-256 等於簽核人核准的 `Rendition.Sha256`。
2. `prepared` 的開頭與 `approved` 逐位元組相同。
3. 預留區前後為 `<` 與 `>`，中間全為 `0`，且除了預留區以外整份檔案都在簽署範圍。
4. 憑證在有效期內，剩餘天數少於 30 天時另行通知。

- [ ] **Step 1: 寫失敗測試**

```csharp
Signed_file_passes_pdfsig_and_openssl();                 // 缺少工具時測試失敗，不可略過
One_changed_byte_fails_in_both_tools();
Key_is_asked_once_and_never_exported();                  // 金鑰替身的 ExportParameters(true) 會丟例外
[Theory] Tampered_preparation_is_refused(string how);    // 改開頭、縮小範圍、預留區非零、位移超出檔案
Different_rendition_than_approved_is_refused();
Timestamp_outage_keeps_the_case_waiting_then_finishes(); // 中斷 3 小時後恢復，只有一份簽章檔、一次生效
Server_lost_while_signing_is_taken_over();               // 租約逾時後由另一台完成
Timestamp_for_another_digest_is_refused();
Expired_certificate_stops_signing_and_tells_the_admin();
Failed_independent_check_never_becomes_effective();      // 引擎回報 valid=false → Failed
Retry_after_a_failure_signs_the_same_approved_file();
Original_file_is_unchanged_and_both_digests_are_audited();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。用 `SignedCms`（detached）與 `CmsSigner`。`signing-certificate-v2`（OID `1.2.840.113549.1.9.16.2.47`）以 `AsnWriter` 編碼。時間戳用 `Rfc3161TimestampRequest.CreateFromSignerInfo` 產生，以未簽署屬性 `1.2.840.113549.1.9.16.2.14` 附上。金鑰與時間戳服務中斷都視為 `InspectionOutcome.Outage`，不計入失敗次數。
- [ ] **Step 4: 建立評估用憑證**。`dev-signing.sh` 產生測試 CA、公司憑證與時間戳憑證，私鑰權限 0600，不進儲存庫。使用測試憑證時，簽核頁印出「測試憑證，不具效力」。
- [ ] **Step 5: 測試通過**，再執行 `tests/signing.sh` 與 `scripts/test.sh`。
- [ ] **Step 6: Commit** `feat(signing): seal approved documents with a company signature and trusted time`

### Task 7: 發布、生效與廢止

**Files:**
- Create: `tests/TraceCase.Tests/PublishTests.cs`
- Modify: `Approvals/Outcomes.cs`、`Documents/{Lifecycle,DocumentService}.cs`、`Jobs/JobRunner.cs`、`Endpoints/DocumentEndpoints.cs`

**Interfaces:**
- Consumes: `IApprovalOutcome`、`Lifecycle.Move`、`Rendition`
- Produces:
  - `PublishOutcome`：`Terms` 為 `{effectiveOn}`。S1 核准後進入 `Approved`，S2 在驗章通過後才進入
  - `Lifecycle.TakeEffect(DateOnly today)`：由 `InternalRunner` 呼叫，使用公司時區。讀取端也以 `EffectiveOn <= today` 判斷，排程延遲不影響讀者
  - `Lifecycle.Retire(Guid actor, Guid documentId, string reason)`：空間管理者廢止目前生效版
  - `DocumentView` 新增 `Stage`、`EffectiveVersion`、`PrimaryAction`（`submit`、`sign`、`revise` 或無）、`Signature`

- [ ] **Step 1: 寫失敗測試**

```csharp
Policy_document_travels_from_draft_to_effective();       // 完整走一次：送審、兩關、簽章、驗章、生效
Future_date_waits_and_todays_date_is_immediate();        // 以 Asia/Taipei 的午夜為界
New_effective_version_retires_the_old_one_in_one_step(); // 任何時刻剛好一個生效版
Two_apis_apply_the_same_date_once();
File_that_cannot_become_a_pdf_is_refused_for_S2();       // 422 not_printable，建議改用其他格式
L5_or_unreleased_versions_cannot_be_submitted();
Primary_action_follows_stage_and_person();               // 狀態 × 身分的完整表格
Retired_document_stays_readable_for_editors_only();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**，測試通過後執行 `scripts/test.sh`。
- [ ] **Step 4: Commit** `feat(publishing): put signed documents into effect on their date`

### Task 8: L4 下載與調降分級

**Files:**
- Create: `src/TraceCase.Core/Documents/{DownloadPass,Relocation}.cs`、`tests/TraceCase.Tests/{PassTests,LowerLevelTests}.cs`
- Modify: `Documents/{DocumentService,LevelRules}.cs`、`Approvals/Outcomes.cs`、`Endpoints/DownloadEndpoints.cs`、`Jobs/JobRunner.cs`

**Interfaces:**
- Consumes: `IApprovalOutcome`、`DocumentService.DemandDownload`、`ObjectStore`
- Produces:
  - `DownloadPass { Guid ApprovalId; Guid PersonId; Guid VersionId; DateTimeOffset Until; DateTimeOffset? UsedAt }`。核准後 15 分鐘內單次有效，由 `Approvals:DownloadMinutes` 設定
  - `LowerLevelOutcome`：`Terms` 為 `{level}`。核准後加入 `Relocate` 工作，將檔案搬到新分級區並重新產生預覽
  - `Fault("approval_required", …, 403)` 保留，改為告訴使用者可以申請

- [ ] **Step 1: 寫失敗測試**

```csharp
L4_download_works_once_within_15_minutes_of_approval();
Two_simultaneous_downloads_with_one_pass_send_one_file();
Pass_is_for_one_person_and_one_version();
Losing_access_after_approval_stops_the_download();       // 傳送中撤權也中止
Raising_the_level_to_L5_voids_the_pass();
Lowering_moves_the_file_and_checks_its_digest();         // 舊區的檔案移除，讀回摘要相同
Lost_server_while_moving_leaves_a_readable_file();       // 任何時刻都能讀到完整檔案
Lowering_cannot_raise_or_reach_the_same_level();
Suspended_shares_stay_suspended_after_lowering();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。單次使用以 `update … where used_at is null` 判斷筆數。搬移順序為寫入新區、讀回核對、更新資料庫、刪除舊檔。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(documents): approve secret downloads and lower levels safely`

### Task 9: 對外分享

這是平台第一個不需登入的入口，**預設關閉**。設定 `External:Enabled=true` 且 `External:BaseUrl` 為 HTTPS 才啟用。

**Files:**
- Create: `src/TraceCase.Core/Sharing/{ExternalLink,ExternalLinkService}.cs`、`src/TraceCase.Api/Endpoints/ExternalEndpoints.cs`、`tests/TraceCase.Tests/ExternalTests.cs`
- Modify: `Approvals/Outcomes.cs`、`Program.cs`（限流）、`deploy/proxy.conf`

**Interfaces:**
- Consumes: `IApprovalOutcome`、`DownloadEndpoints` 的串流與摘要核對
- Produces:
  - `ExternalLink { Guid Id; Guid VersionId; byte[] TokenHash; Guid CreatedById; string Recipient; DateTimeOffset ExpiresAt; int MaxDownloads; int Downloads; DateTimeOffset? RevokedAt }`。網址使用 32 位元組亂數，資料庫只存 SHA-256
  - `ExternalOutcome`：L1 由編輯者直接建立，L2、L3 經簽核，L4、L5 回 403 `external_forbidden`
  - 期限預設 7 天，最長 30 天。下載次數預設 5 次
  - 端點：`GET /s/{token}`（頁面）、`POST /api/external/{token}/download`、`GET /api/documents/{id}/links`、`DELETE /api/links/{id}`

- [ ] **Step 1: 寫失敗測試**

```csharp
Feature_is_closed_by_default();                          // 所有對外端點 404
L4_and_L5_can_never_be_shared_outside();
Link_points_to_the_approved_version_even_after_an_update();
Raised_level_deleted_document_or_revoked_link_stops_at_once();
Unknown_expired_and_revoked_links_look_the_same();
Download_limit_holds_under_parallel_requests();
Page_shows_only_the_file_name_and_size();                // 不含部門、人名、內部代碼
Guessing_is_rate_limited();                              // 每個來源位址每分鐘 20 次
Token_never_appears_in_logs_or_audit();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**，測試通過後執行 `scripts/test.sh`。只有 `External:TrustedProxy` 列出的代理，才採用其轉送的來源位址。
- [ ] **Step 4: Commit** `feat(sharing): hand approved files to outside recipients through expiring links`

### Task 10: 簽核介面

**前置條件：任務 4 的設計稿已由使用者確認。**

**Files:**
- Create: `client/pages/{Approvals,Approval,Routes,External}.tsx`、`client/{Notices,Confirm,Submit}.tsx`、`tests/approvals.cjs`
- Modify: `client/{main,Side,api,events}.tsx`、`client/pages/{Home,Document,Admin,Login}.tsx`、`client/styles.css`、`tests/spaces.cjs`

**Interfaces:**
- Consumes: 任務 1 至 9 的端點、`contracts/openapi.json` 產生的 `client/schema.d.ts`

- [ ] **Step 1: 寫失敗的瀏覽器流程** `tests/approvals.cjs`

```text
1 編輯者送審制度，送出前看到會經過誰
2 主管從通知點入，看差異與完整文件，再次驗證後核准
3 稽核核准，文件顯示「待簽章」，隨後「生效中」，下載的 PDF 通過 pdfsig
4 退回附意見，申請人修正後重送
5 轉派、加簽、代理
6 L4 申請下載，核准後下載一次，第二次被拒並說明原因
7 調降分級後可直接下載
8 對外分享：未登入的瀏覽器下載，撤銷後失效
9 另一個部門開啟簽核案網址得到「找不到」
10 只用鍵盤完成一次核准；390 px 寬度完成一次核准
11 簽核中途停掉事件串流，畫面仍會更新
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 依確認的設計稿實作**。右上角只有一個主要按鈕，依 `PrimaryAction` 顯示。
- [ ] **Step 4: 對照設計稿逐張看截圖**，並檢查實際畫面的文字對比。
- [ ] **Step 5: 測試通過**，與 `tests/spaces.cjs` 同時執行。
- [ ] **Step 6: Commit** `feat(client): approve, sign and publish from one inbox`

### Task 11: 部署與階段驗收

**Files:**
- Modify: `deploy/{compose.yaml,up.sh,proxy.conf}`、`tests/failover.sh`、`tests/failover.cjs`、`docs/platform.md`、`README.md`、`.github/workflows/test.yml`

- [ ] **Step 1: 寫失敗測試**，`tests/failover.cjs` 加入：

```text
7 停止時間戳服務後核准，案件停在「待簽章」；重啟後生效，且只有一份簽章檔
8 簽章途中強制停止一台 API，由另一台完成
9 引擎容器內找不到簽章憑證與私鑰，也連不到時間戳服務
10 停掉一台 API，另一台的使用者仍收到通知
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。簽章憑證以唯讀 secret 只掛載到 `api1`、`api2`。`tsa` 只在評估設定中啟動。
- [ ] **Step 4: 執行** `tests/failover.sh`、`tests/spaces.cjs`、`tests/approvals.cjs`、`tests/signing.sh`，預期全部通過。
- [ ] **Step 5: 更新 `docs/platform.md`**：簽核角色、流程設定、更換正式憑證與時間戳、對外分享的開啟條件、仍不能做的事。
- [ ] **Step 6: 人工驗收**：用 Adobe Acrobat Reader 開啟簽章 PDF，匯入測試根憑證後確認顯示有效。這一步需要使用者協助。
- [ ] **Step 7: Commit** `feat(deploy): keep signing through outages and document the approval stage`

---

## 驗收對照

| 方案的條件 | 證明 |
| --- | --- |
| 制度文件完成會簽並產生 PDF（階段 2） | 任務 7 `Policy_document_travels_from_draft_to_effective`、任務 10 情境 1 至 3 |
| 至少兩套獨立工具驗章通過（階段 2） | 任務 6 `Signed_file_passes_pdfsig_and_openssl`，加上任務 11 的 Acrobat |
| 改動一個位元組即驗章失敗（階段 2） | 任務 6 `One_changed_byte_fails_in_both_tools` |
| 一套引擎、一個待辦匣（7.3、第 8 節） | 任務 2 的 `IApprovalOutcome`、任務 3 `Inspection_reviews_appear_in_the_same_inbox` |
| 不能自簽、不能佔兩關、摘要改變即失效（7.3） | 任務 2 對應的三項測試 |
| 簽章或時間戳中斷時停在「待簽章」（第 10 節） | 任務 6 中斷測試、任務 11 情境 7 |
| 分級對應的下載與對外規則（7.4） | 任務 8、任務 9 |

任務順序：1 → 2 → 3，2 → 5 → 6 → 7，2 → 8 → 9，全部 → 10 → 11。任務 4 提早開始，任務 10 要等它確認。
