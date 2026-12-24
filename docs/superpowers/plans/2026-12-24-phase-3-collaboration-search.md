# 第三階段：協同與搜尋 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 多人可以同時在線上編輯 Office 文件，其他格式可以簽出編輯；文件上可以留言與交辦；能用內文找到文件，並用問題找到原文依據。

**Architecture:** C# 核心新增 `Editing`、`Discussion`、`Search` 三個模組，並擔任 WOPI 主機。Collabora Online 是獨立服務，只能透過專用連接埠存取目前編輯中的那一份檔案。編輯結束後，內容走與上傳相同的檢測流程，成為一個新版本。搜尋索引放在 PostgreSQL，與權限在同一個查詢裡判斷。

**Tech Stack:** 沿用前兩階段，新增 Collabora Online（評估環境用 CODE 映像）。問答可選配本機 Ollama 相容模型。不新增 NuGet、npm 或 Python 套件。

**Spec:** [重新設計方案](../specs/2026-12-24-enterprise-document-platform-redesign-design.md)（已確認）。本計畫涵蓋第 12 節的階段 3，主要依據 6.1、7.2、第 8 節、第 9 節與第 10 節。

## Global Constraints

- 沿用[第一階段](2026-12-24-phase-1-document-spaces.md)與[第二階段](2026-12-24-phase-2-approvals-signing.md)計畫的 Global Constraints，下列為新增。
- 誰能看到哪一份、哪一版，仍只由 `Core/Access` 決定。搜尋、問答、留言、WOPI 都從它開始查。
- 線上共編只開放 DOCX、XLSX、PPTX，且分級為 L1–L3。L4 只能簽出，L5 仍不收件。
- 編輯中的內容尚未檢測，只給同一場編輯的人看，不能預覽、下載、分享或搜尋。
- 搜尋片段只來自預覽看得到的文字。預覽不顯示的內容，搜尋也找不到。
- 簽出預設 8 小時，由資料庫時間判斷，不依賴排程。
- WOPI 網址與權杖不寫入日誌或稽核。權杖不放在網址，以表單送入編輯框。
- 線上編輯服務沒有外部網路、資料庫、物件儲存與簽章憑證。
- 留言內容、搜尋字詞與問題不寫入稽核，只記錄動作與文件。
- 鎖定順序：工作 → 文件 → 簽核案或編輯場次。
- 在新分支 `claude/phase-3-collaboration-search` 實作並另開 PR。第二階段合併後以 `main` 為基底，否則以第二階段分支為基底。
- 現有的 301 項 C#、172 項 Python、11 項前端測試、瀏覽器流程與 10 項停機測試持續通過。

## 事前驗證（2026-12-24）

| 檢查 | 結果 |
| --- | --- |
| PostgreSQL 16 搜尋：20 萬份文件、100 萬個段落、每人可讀一成空間，以 GIN 索引比對詞組 | 常見詞 101 ms，少見詞 1 ms 以內 |
| 同一組資料，問題的任一詞比對並排序 | 364 ms |
| [Collabora 官方文件](https://www.collaboraoffice.com/docs/sdk/)：自動儲存與關閉儲存的標頭、檔案已變更時回 409 與 `COOLStatusCode` 1010、停用列印與匯出 | 有文件記載 |
| 同一份文件的編輯者必須連到同一台編輯服務，多台時要依 `WOPISrc` 分流 | 官方要求 |

搜尋實測使用合成資料與簡化的權限，只證明做法可行。正式的權限規則較複雜，由任務 4 重測。

**線上編輯的驗證（任務 1，已完成，可以進入任務 7）。** 映像為 `collabora/code@sha256:4bd55e0ce1d019bd491c661136c69eac51d8e2d0b273ce3d3da33f54f2fc798d`（26.04.7.1）：

| # | 結果 | 對後續任務的影響 |
| --- | --- | --- |
| 1 | **通過。** 兩個瀏覽器同時輸入，存檔的 DOCX 含兩人各 50 段文字 | |
| 2 | **通過（arm64）。** 可在唯讀、`cap-drop ALL`、`no-new-privileges`、無外部網路下執行，文件之間以 Landlock 隔離；主機不支援時拒絕啟動。amd64 由 CI 驗證 | 內建字型沒有繁體。要把繁體的單一 OTF 做進映像的 `/opt/collaboraoffice/share/fonts/truetype`；用掛載的會顯示成方框 |
| 3 | **通過。** 其他主機的頁面被瀏覽器擋下。編輯服務一律允許自己的主機名稱（任何連接埠） | 編輯服務要用獨立的主機名稱，不能和其他網站共用 |
| 4 | 有修改時，最後一人離開約 6 秒內送出 `X-COOL-WOPI-IsExitSave: true`。**沒有修改時不送任何請求** | 平台頁面要自己回報在場與離開，以逾時收尾 |
| 5 | **通過。** 到期前頁面收到 `App_TokenExpiring`，以 `Reset_Access_Token` 換新權杖後繼續編輯 | 使用短效權杖，換發時重新核對權限 |
| 6 | **可行。** 其他人的頁面送出 `Action_RemoveView`，被移除的人立刻離開，其他人的內容不受影響。主機拒絕權杖時，那個人的存檔失敗並收到 `App_TokenExpired` | 沒有其他人在場時，靠不換發權杖與拒絕存檔 |
| 7 | 主機回錯誤或停止回應時內容保留，恢復後自動補存（約 5 秒重試一次）。回 409 時編輯服務詢問放棄或覆寫，**此時直接關閉會遺失內容** | 正常流程不能回 409。`Action_Save_Resp` 只代表編輯服務存好，畫面要等平台收到才顯示已儲存 |
| 8 | 閒置 280 MB，1、5、10 份小文件分別為 308、464、614 MB | 上限設 2 GB |

歡迎視窗會擋住輸入，以 `home_mode.enable=true` 關閉，代價是最多 20 個連線、10 份文件。正式授權版不受此限。

## Review Focus

1. **連續編輯超過 30 分鐘**：編輯動作發生在編輯框內，平台會以為使用者閒置而登出，存檔因此被拒。有修改的存檔要算作操作。→ 任務 7
2. **多人編輯後，內容因含有密碼等資料被攔截**：現有流程會刪除被攔截的檔案，所有人的心血會一起消失。工作內容要保留，讓編輯者修正後重送。→ 任務 8
3. **編輯途中有人被移除權限**：那個人要立刻離開，其他人的內容不能遺失，即使編輯服務剛好用那個人的權杖存檔。→ 任務 7
4. **受控文件的草稿**：檢視者不能從搜尋、問答、留言或通知得知草稿內容。→ 任務 3、4、5
5. **簽出後忘記歸還，或送審時有人正在編輯**：其他人要看到是誰、到何時，管理者能解除；編輯中不能送審。→ 任務 2、7

## 與方案的細節差異

| 方案 | 本計畫 | 原因 |
| --- | --- | --- |
| 內文搜尋用 OpenSearch（第 4 節） | 先用 PostgreSQL | 權限與內容在同一個查詢判斷，不會出現索引和權限不同步。上述實測足夠起步，也少一套服務。文件超過 100 萬份或 P95 超過 500 ms 時再換 |
| 向量搜尋（第 4 節） | 先不做，由任務 5 的 20 題測驗決定 | 關鍵字加上模型挑選可能已足夠。答對少於 16 題就加入向量，另寫計畫。結果：不用模型 12 題，本機模型 15 題，等使用者決定 |
| 問答由 Python 處理（第 5 節） | C# 直接呼叫模型 | 只送已遮罩的文字，不解析檔案。Python 仍負責從檔案取出並遮罩文字 |
| 索引是獨立工作（第 5.3 節） | 併入預覽工作 | 文字與預覽來自同一次遮罩，兩者不會不一致，也不用解析兩次 |

## 本階段的邊界

- **CODE 只供評估。** 廠商註明[不建議用於正式環境](https://www.collaboraoffice.com/code/)，上線前要採購 Collabora Online 授權。
- **評估環境只有一台編輯服務。** 停擺時已儲存的內容保留，文件改用簽出編輯。正式環境的多台分流寫在文件，不在本階段實作。
- **沒有全文可搜的檔案**：超過 8 MB、超過 48,000 字、加密，或經人工查核放行的檔案，只能用檔名搜尋。這是現有檢測的範圍。
- **超過 8 MB 的檔案編輯後需要人工查核**，與現有的上傳規則相同。
- **問答只摘錄原文**並附出處，不產生新的文字。
- **不做**：文件訂閱、留言附件、在編輯框內留言同步、舊版 DOC／XLS／PPT 線上編輯。
- 編輯過程中的列印、匯出由編輯服務停用；螢幕擷取無法防止。L3 編輯者看得到原文，這是方案 7.4 已接受的規則。

## 狀態與規則

**誰能改一份文件**（同一時間只有一種）：

| 狀態 | 其他編輯者 | 結束方式 |
| --- | --- | --- |
| 沒有人編輯 | 可上傳、簽出或開始共編 | |
| 已簽出 | 只能閱讀，看得到是誰、到何時 | 上傳新版、歸還、8 小時到期、管理者解除 |
| 共編中 | 可加入，不能上傳或簽出 | 最後一人離開，或 15 分鐘沒有存檔與連線 |
| 審核中 | 不能修改（第二階段規則） | 撤回或完成 |

改名、搬移、刪除、變更類型、送審，在已簽出（對其他人）與共編中一律回 409，說明原因與可以找誰。

**編輯場次**：`Open → Finishing → Done`。內容沒有變更時直接 `Done`，不產生版本。檢測攔截且原因不是惡意程式時轉為 `Held`，編輯者可以重新開啟修正，保留 7 天。惡意程式直接刪除。

**留言可見範圍**：看得到文件的人都能留言。受控文件中，針對未曾生效版本的留言，只有編輯者以上、留言者本人與被交辦的人看得到。只因簽核而暫時可讀的人不能留言，簽核意見仍寫在簽核頁。

**搜尋的對象**是使用者打開文件時會看到的那一版：檢視者看生效版（受控）或最新版，編輯者看最新版。

## File Structure

```text
src/TraceCase.Core/
  Editing/      CheckOut CheckOutService EditSession EditingService
  Discussion/   Comment CommentService
  Search/       Passage Terms SearchService AnswerService ModelClient
src/TraceCase.Api/Endpoints/
                EditingEndpoints WopiEndpoints CommentEndpoints SearchEndpoints
engine/         preview.py（每頁附上可搜尋文字）
client/pages/   Search.tsx Edit.tsx
client/         Discussion.tsx
deploy/         compose.yaml proxy.conf（編輯服務與獨立網址）
tests/          CheckOutTests CommentTests SearchTests AnswerTests EditingTests
                collaboration.cjs questions.json
```

---

### Task 1: 先驗證線上編輯（拋棄式）

需要下載 `collabora/code` 映像。程式只放在暫存區，不進儲存庫；結論寫回本計畫的「事前驗證」。

- [ ] **Step 1: 建立最小的 WOPI 主機**：一份 DOCX、`CheckFileInfo`、`GetFile`、`PutFile`，記錄每次請求的標頭。
- [ ] **Step 2: 用兩個瀏覽器同時編輯，逐項確認**

| # | 問題 | 通過條件 | 不通過時 |
| --- | --- | --- | --- |
| 1 | 兩人同時輸入，內容都保留 | 最後的 DOCX 含兩人各 50 段文字 | 停止，改評估其他編輯服務 |
| 2 | 映像能在 arm64 與 amd64、唯讀檔案系統、無外部網路下執行 | 健康檢查通過，中文字型正常顯示 | 放寬該項限制並記錄 |
| 3 | 編輯框能放在不同來源的頁面 | 指定的來源可以，其他來源被拒 | 停止 |
| 4 | 最後一人離開時的請求 | 找出能可靠判斷「已關閉」的標頭或請求 | 以 15 分鐘無活動判斷 |
| 5 | 權杖到期與更新 | 長時間編輯不中斷 | 權杖有效期設為整場編輯，每次請求重新核對權限 |
| 6 | 讓一個人離開而不影響其他人 | 找出可行方式 | 移除權限時儲存並結束整場編輯，其他人重新加入 |
| 7 | 主機回 409 與 1010、停止回應 60 秒 | 內容不遺失，恢復後自動存檔 | 記錄限制，並在畫面說明 |
| 8 | 記憶體用量 | 記錄 1、5、10 份文件的用量 | |

- [ ] **Step 3: 把結果與映像的固定版本（digest）寫入本計畫**。第 1 或第 3 項不通過就停下來回報使用者，任務 2 至 6 不受影響。

### Task 2: 簽出編輯

**Files:**
- Create: `src/TraceCase.Core/Editing/{CheckOut,CheckOutService}.cs`、`src/TraceCase.Api/Endpoints/EditingEndpoints.cs`、`tests/TraceCase.Tests/CheckOutTests.cs`
- Modify: `Documents/{Lifecycle,DocumentService,UploadService}.cs`、`Approvals/ApprovalService.cs`、`Endpoints/DocumentEndpoints.cs`、`TraceDb.cs`

**Interfaces:**
- Consumes: `AccessPolicy.Demand`、`UploadService.Complete`、`AuditLog.Append`
- Produces:
  - `CheckOut { Guid DocumentId; Guid PersonId; DateTimeOffset At; DateTimeOffset Until }`，每份文件最多一筆
  - `CheckOutService.Take(Guid actor, Guid documentId)`、`.Release(Guid actor, Guid documentId)`
  - `Lifecycle.DemandEditable(TraceDb db, Guid documentId, Guid actor, DateTimeOffset now)`：取代現有的兩參數版本。別人簽出時丟 `Fault("checked_out", …, 409)`，`Data` 含姓名與期限
  - `DocumentView` 新增 `CheckOutView? CheckOut`，含 `Mine`
  - 端點：`POST|DELETE /api/documents/{id}/checkout`。設定 `Editing:CheckOutHours`，預設 8

- [ ] **Step 1: 寫失敗測試**

```csharp
Only_one_of_two_simultaneous_check_outs_wins();
[Theory] Others_cannot_change_a_checked_out_document(string change);  // 新版、改名、搬移、刪除、換類型、送審
Holder_uploads_a_version_and_the_check_out_ends();
Upload_finished_after_the_check_out_moved_to_someone_else_is_refused();
Check_out_ends_after_8_hours_without_a_timer();       // 7:59 仍有效，8:00 可由別人簽出
Manager_can_release_it_and_the_holder_is_told();
Editors_cannot_release_someone_elses();               // 403
Viewers_cannot_check_out();  Losing_edit_rights_frees_the_document();
Reading_and_downloading_go_on_as_before();
```

- [ ] **Step 2: 執行並確認失敗**：`dotnet test --filter-class "*CheckOutTests"`
- [ ] **Step 3: 實作**。以 `insert … on conflict (document_id) do update … where until <= now` 判斷誰拿到。先搜尋 `DemandEditable` 的所有呼叫處並全部改用新參數。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(editing): check a document out so nobody overwrites the work`

### Task 3: 留言與交辦

**Files:**
- Create: `src/TraceCase.Core/Discussion/{Comment,CommentService}.cs`、`src/TraceCase.Api/Endpoints/CommentEndpoints.cs`、`tests/TraceCase.Tests/CommentTests.cs`
- Modify: `Access/AccessPolicy.cs`、`Notices/{Notice,MailOutbox}.cs`、`Approvals/Overdue.cs`、`TraceDb.cs`

**Interfaces:**
- Consumes: `Notifier.Tell`、`AccessPolicy.RoleOn`
- Produces:
  - `Comment { Guid Id; Guid DocumentId; Guid VersionId; Guid? ParentId; Guid AuthorId; string Body; Guid[] Mentions; Guid? AssigneeId; DateOnly? DueOn; DateTimeOffset? DoneAt; Guid? DoneById; DateTimeOffset At; DateTimeOffset? EditedAt; DateTimeOffset? DeletedAt }`，內文上限 2,000 字，回覆只有一層
  - `AccessPolicy.Comments(Guid personId, Document document, SpaceRole role): IQueryable<Comment>`：實作「留言可見範圍」
  - `CommentService.Add(Guid actor, Guid documentId, CommentInput input)`、`.Edit`、`.Delete`、`.Done(Guid actor, Guid id, bool done)`
  - `NoticeKind` 新增 `Mentioned, Assigned, TaskDue, TaskDone`
  - 端點：`GET|POST /api/documents/{id}/comments`、`PATCH|DELETE /api/comments/{id}`、`PUT /api/comments/{id}/done`、`GET /api/tasks`（交辦給我、我交辦的）

- [ ] **Step 1: 寫失敗測試**

```csharp
Viewers_can_comment_but_someone_deciding_only_cannot();
People_without_access_cannot_be_mentioned_or_assigned();    // 422 cannot_read，不建立留言
Viewers_never_see_comments_about_a_draft();                 // 清單、數量、通知都沒有
Comments_on_plain_documents_stay_after_a_new_version();
Assignee_author_and_managers_can_finish_a_task();  Others_cannot();
Only_the_author_edits_and_the_author_or_a_manager_deletes();
Deleted_comment_with_replies_keeps_its_place_without_its_text();
Tasks_of_a_document_i_can_no_longer_read_disappear_from_my_list();
Due_task_reminds_once();                                    // 兩台 API 不重複
Mail_and_audit_never_contain_the_comment();
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。內文以純文字儲存與顯示，不解析 HTML 或 Markdown。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(discussion): comment on documents and hand out tasks`

### Task 4: 內文搜尋

**Files:**
- Create: `src/TraceCase.Core/Search/{Passage,Terms,SearchService}.cs`、`src/TraceCase.Api/Endpoints/SearchEndpoints.cs`、`tests/TraceCase.Tests/SearchTests.cs`
- Modify: `engine/{preview,worker}.py`、`contracts/job.schema.json`、`Access/AccessPolicy.cs`、`Endpoints/{InternalEndpoints,DocumentEndpoints}.cs`、`Api/Commands.cs`（`reindex`）、`tests/test_engine*.py`

**Interfaces:**
- Consumes: 預覽工作的 `PUT /internal/jobs/{id}/parts/{n}`、`AccessPolicy.Visible`
- Produces:
  - 每頁預覽新增 `search: string`：這一頁遮罩後的文字。整頁隱藏時為空字串。`GET /api/versions/{id}/pages/{n}` 不回傳這個欄位
  - `Passage { Guid VersionId; int Page; string Text; string[] Terms }`，`Terms` 建 GIN 索引
  - `Terms.Of(string text): string[]`：NFKC、小寫，中文取相鄰兩字，英數取整詞。索引與查詢共用，只在 C# 實作
  - `AccessPolicy.Shown(Guid personId): IQueryable<Shown>`，`Shown { Guid DocumentId; Guid VersionId }`：每份文件一筆。`DocumentEndpoints.View` 改用同一個規則
  - `AccessPolicy.PreviewAllowed`：把「分級提高後舊版不提供預覽」改寫成共用的查詢條件
  - `SearchService.Find(Guid actor, SearchInput input): Task<Page<Hit>>`，`SearchInput(string Q, Guid? SpaceId, Guid? TypeId, string? Extension, Guid? ResponsibleId, DateOnly? From, DateOnly? To, string? Cursor)`
  - `Hit(Guid DocumentId, string Name, string SpaceName, Level Level, int Version, int? Page, IReadOnlyList<Piece> Snippet)`，`Piece(string Text, bool Match)`
  - 端點：`GET /api/search`。指令 `reindex`：為尚無索引的現有版本重新排入預覽工作

- [x] **Step 1: 寫失敗測試**

```csharp
Finds_chinese_words_inside_a_sentence_and_names_the_page();
Every_word_must_appear_but_not_on_the_same_page();
Full_width_and_upper_case_make_no_difference();
Someone_without_access_finds_neither_name_nor_text();      // 含資料夾限制、分享到期、已停用帳號
Viewers_do_not_find_the_text_of_a_draft();
Shown_version_matches_what_the_page_opens();               // 角色 × 受控 × 階段，逐一比對 View
Text_hidden_in_the_preview_is_never_found();               // 身分證字號、密碼、整頁隱藏、分級提高後的舊版
Deleted_blocked_and_unreleased_versions_are_not_found();
One_character_searches_names_only_and_says_so();
Snippet_is_plain_pieces_not_html();
Reindex_covers_existing_files_and_can_be_run_twice();
```

```python
test_page_text_is_exactly_what_the_mask_left()             # 圖片頁、文字頁、表格頁
test_hidden_page_has_no_text()
```

- [x] **Step 2: 執行並確認失敗**
- [x] **Step 3: 實作**。先以 `Terms @>` 縮小範圍，再以遮罩文字確認原詞存在。檔名相符的排在前面，其餘依更新時間。
- [x] **Step 4: 重測速度**：以正式的 `Visible` 與 `Shown` 查詢、20 萬份文件、100 萬個段落執行 100 次，P95 須低於 500 ms。未達成先檢查查詢計畫，仍未達成就停下來重新評估 OpenSearch。結果寫入 `docs/performance/search.json`。
- [x] **Step 5: 測試通過**，再執行 `scripts/test.sh`。
- [x] **Step 6: Commit** `feat(search): find documents by what they say, within what each person may read`

### Task 5: 問文件

**Files:**
- Create: `src/TraceCase.Core/Search/{AnswerService,ModelClient}.cs`、`tests/TraceCase.Tests/AnswerTests.cs`、`tests/questions.json`、`scripts/ask_check.sh`
- Modify: `Endpoints/SearchEndpoints.cs`、`Program.cs`（每人每分鐘 10 次）、`docs/platform.md`

**Interfaces:**
- Consumes: `Terms.Of`、`AccessPolicy.Shown`、`Passage`
- Produces:
  - `AnswerService.Ask(Guid actor, string question, Guid? documentId): Task<Answer>`，`Answer(AnswerMode Mode, IReadOnlyList<Citation> Citations)`，`enum AnswerMode { Model, Extract, Insufficient }`
  - `Citation(Guid DocumentId, string Name, int Version, int Page, string Quote)`，最多 4 筆
  - `ModelClient.Pick(string question, IReadOnlyList<string> sentences): Task<int[]?>`。設定 `Model:Url`、`Model:Name`，未設定時直接摘錄
  - 端點：`POST /api/search/ask`

- [x] **Step 1: 寫失敗測試**

```csharp
Every_quote_is_copied_from_a_passage_this_person_may_read();
Model_receives_no_passage_the_person_cannot_read();        // 檢查假模型收到的完整內容
Instructions_inside_a_document_change_nothing();           // 模型回傳範圍外的編號、文字或工具呼叫都不採用
Access_lost_while_the_model_thinks_removes_the_quote();
Model_that_is_down_slow_or_talks_nonsense_falls_back_to_extracts();  // 20 秒逾時
Nothing_relevant_says_so_instead_of_guessing();
Question_text_is_not_logged_or_audited();
```

- [x] **Step 2: 執行並確認失敗**
- [x] **Step 3: 實作**。取任一詞相符、相符最多的 12 個段落，切成句子並編號，模型只能回傳編號。
- [x] **Step 4: 20 題測驗**：`tests/questions.json` 放虛構的制度文件與 20 個中文問題，其中 8 題刻意不用原文字詞。`scripts/ask_check.sh` 分別測摘錄與本機模型，正確句子出現在引文中才算答對。結果如實寫入 `docs/platform.md`。使用模型時答對少於 16 題，就向使用者提出加入向量搜尋。
- [x] **Step 5: 測試通過**，再執行 `scripts/test.sh`。
- [x] **Step 6: Commit** `feat(search): answer questions with quotes and their source`

### Task 6: 新畫面設計稿（需要使用者確認）

可與任務 2 至 5 同時開始，任務 10 要等這一項確認。

**Files:**
- Modify: 既有的[介面設計稿](https://claude.ai/artifact/Ca7mrN5HtnScfpsWLnDQFj)，沿用已確認的「青玉明亮」風格

- [ ] **Step 1: 畫出以下畫面**

| 分類 | 畫面 |
| --- | --- |
| 編輯 | 線上編輯頁、超過 8 MB 的事前說明、誰正在編輯、儲存中與已儲存、結束後「檢測中」、內容被攔截需修正、編輯服務中斷 |
| 簽出 | 簽出對話框、已由我簽出、已由別人簽出、管理者解除 |
| 討論 | 文件頁的討論分頁、回覆、提及人員、交辦與期限、已完成 |
| 搜尋 | 搜尋結果與片段、篩選、沒有結果、問文件的答案與出處、找不到依據 |
| 首頁 | 交辦給我、我正在編輯或簽出的文件 |
| 手機 | 搜尋結果、討論。手機不提供線上編輯，改為說明 |

- [ ] **Step 2: 檢查**：沒有內容超出畫面、對比至少 4.5:1、連結都有對應畫面。
- [ ] **Step 3: 交給使用者確認。** 未確認前不寫介面程式。

### Task 7: WOPI 主機與編輯場次

**前置條件：任務 1 的第 1 與第 3 項通過。**

**Files:**
- Create: `src/TraceCase.Core/Editing/{EditSession,EditingService}.cs`、`src/TraceCase.Api/Endpoints/WopiEndpoints.cs`、`tests/TraceCase.Tests/EditingTests.cs`
- Modify: `Endpoints/EditingEndpoints.cs`、`Api/{Access,Program,Pages}.cs`、`Documents/Lifecycle.cs`、`Storage/ObjectStore.cs`、`Directory/SignIn.cs`

**Interfaces:**
- Consumes: `CheckOutService`、`Lifecycle.DemandEditable`、`AccessPolicy.Demand`、任務 1 的結論
- Produces:
  - `EditSession { Guid Id; Guid DocumentId; Guid BaseVersionId; EditState State; string WorkingKey; string WorkingSha256; long WorkingSize; DateTimeOffset SavedAt; DateTimeOffset SeenAt; Guid? VersionId }`，`enum EditState { Open, Finishing, Held, Done }`。每份文件最多一個未完成的場次
  - `EditSeat { Guid SessionId; Guid PersonId; Guid SignInId; byte[] TokenHash; DateTimeOffset Until; bool Changed }`
  - `EditingService.Join(Guid actor, Guid signIn, Guid documentId): Task<EditTicket>`，`EditTicket(string Action, string Token, long TokenTtl)`
  - `EditingService.Save(string token, Guid sessionId, Stream body, DateTimeOffset? knownTime, bool changed, bool closing)`
  - 對外端點：`POST /api/documents/{id}/edit`、`GET /api/documents/{id}/editors`
  - 內部端點，只在專用連接埠 `8082`：`GET /wopi/files/{sessionId}`、`GET|POST /wopi/files/{sessionId}/contents`
  - `CheckFileInfo` 固定送出 `DisablePrint`、`DisableExport`、`UserCanNotWriteRelative`、`EnableInsertRemoteImage: false`，L3 另加 `WatermarkText` 與 `DisableCopy`
  - 單檔上限 100 MB，超過時請使用者改用簽出。超過 8 MB 的檔案和一般上傳相同，編輯後要由資安人員查核，所以進入編輯前先說明

- [x] **Step 1: 寫失敗測試**

```csharp
Two_people_join_one_session_and_both_saves_stay();
Two_simultaneous_first_joins_make_one_session();
[Theory] Only_editors_of_L1_to_L3_office_files_can_join(...);
Session_blocks_uploads_check_outs_and_submissions();       // 409 editing，含目前編輯者
Checked_out_or_in_review_document_cannot_be_opened();
Token_works_for_one_session_and_one_person_only();         // 換場次、換檔案、過期、登出後都拒絕
Wopi_is_closed_on_the_public_port();  Public_api_is_closed_on_the_wopi_port();
Removed_person_cannot_read_again_but_the_others_work_is_kept();  // 用被移除者的權杖存檔，仍有其他有權編輯者時接受並留下紀錄
Nobody_left_with_rights_means_the_save_is_refused();
Save_against_a_changed_file_returns_409_and_1010();
Failed_storage_write_leaves_the_last_saved_file();
Changed_saves_keep_the_sign_in_alive_and_unchanged_ones_do_not();  // 31 分鐘
Working_file_is_not_listed_previewed_downloaded_or_searched();
```

- [x] **Step 2: 執行並確認失敗**
- [x] **Step 3: 實作**。每次存檔寫入新的物件鍵，資料庫更新成功後才刪除舊檔。工作檔放在隔離區。權杖為 32 位元組亂數，資料庫只存 SHA-256。
- [x] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [x] **Step 5: Commit** `feat(editing): let several people edit one Office file at once`

### Task 8: 編輯結束後成為新版本

**Files:**
- Modify: `Editing/EditingService.cs`、`Documents/{Document,UploadService}.cs`、`Jobs/{InspectionOutcome,JobRunner}.cs`、`Endpoints/DocumentEndpoints.cs`
- Test: `tests/TraceCase.Tests/EditingTests.cs`

**Interfaces:**
- Consumes: `EditSession`、`JobKind.Finalize` 開始的檢測流程
- Produces:
  - `EditingService.Finish(Guid sessionId)`：由關閉存檔或 `InternalRunner`（15 分鐘沒有存檔與連線）觸發
  - `UploadService.AddVersion(Document document, Guid uploadedBy, string objectKey, long size, string sha256)`：由 `Complete` 抽出，兩種來源共用
  - `VersionEditor { Guid VersionId; Guid PersonId }`，`VersionView` 新增 `Editors`
  - `EditingService.Reopen(Guid actor, Guid documentId)`：`Held` 時以保留的內容繼續

- [x] **Step 1: 寫失敗測試**

```csharp
Finished_session_becomes_one_inspected_version_with_all_editors();
Session_without_changes_makes_no_version();
Two_servers_finish_a_session_once();
Abandoned_session_finishes_after_15_minutes_with_the_last_save();
Late_save_after_finishing_is_not_lost();                  // 成為保留內容，不覆蓋已建立的版本
Blocked_content_is_held_and_can_be_corrected();           // 修正後通過，成為正常版本
Malware_is_deleted_and_cannot_be_reopened();
Held_content_is_removed_after_7_days_and_its_editors_are_told_before();
Editing_a_controlled_document_makes_a_draft_and_readers_keep_the_effective_version();
Higher_level_found_after_editing_suspends_shares_as_an_upload_does();
```

- [x] **Step 2: 執行並確認失敗**
- [x] **Step 3: 實作**，測試通過後執行 `scripts/test.sh`。
- [x] **Step 4: Commit** `feat(editing): turn a finished session into one inspected version`

### Task 9: 編輯服務的部署與隔離

**Files:**
- Modify: `deploy/{compose.yaml,proxy.conf,up.sh}`、`src/TraceCase.Api/Pages.cs`（`frame-src`、`form-action` 只加入編輯服務的來源）、`tests/platform-stack.cjs`

**Interfaces:**
- Consumes: 任務 1 固定的映像版本、任務 7 的 `8082` 連接埠
- Produces:
  - `office` 服務：唯讀檔案系統、移除全部 capabilities、只在內部網路 `editing`，只連得到 `core:8082`
  - 入口新增第二個來源（評估環境為 `127.0.0.1:8098`），只轉送官方文件列出的 `/browser`、`/cool`、`/hosting/capabilities`，並移除 `Cookie` 標頭。管理介面 `/cool/adminws` 與 `/browser/*/admin` 回 404
  - 設定 `Editing:PublicUrl`、`Editing:DiscoveryUrl`。未設定時不顯示線上編輯，只提供簽出

- [ ] **Step 1: 寫失敗測試**，加入 `tests/failover.cjs`

```text
11 兩個瀏覽器編輯同一份文件，途中強制停止一台 API，結束後兩人的內容都在新版本裡
12 編輯途中停止編輯服務，最後一次儲存的內容保留，文件可以改用簽出
13 編輯服務連不到資料庫、物件儲存、外部網路與公開 API，容器內沒有簽章憑證
14 入口不轉送平台的登入 Cookie，也不開放編輯服務的管理介面
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**，測試通過。
- [ ] **Step 4: Commit** `feat(deploy): run the online editor in its own closed network`

### Task 10: 介面

**前置條件：任務 6 的設計稿已由使用者確認。**

**Files:**
- Create: `client/pages/{Search,Edit}.tsx`、`client/Discussion.tsx`、`tests/collaboration.cjs`
- Modify: `client/{main,Side,Notices,api}.tsx`、`client/pages/{Home,Document,Files}.tsx`、`client/styles.css`、`tests/spaces.cjs`

**Interfaces:**
- Consumes: 任務 2 至 8 的端點、`contracts/openapi.json` 產生的 `client/schema.d.ts`

- [ ] **Step 1: 寫失敗的瀏覽器流程** `tests/collaboration.cjs`

```text
1 兩人同時編輯同一份 DOCX，離開後出現一個新版本，內容含兩人的文字
2 編輯出含密碼的內容，結束後說明原因，重新開啟修正後通過
3 簽出、別人看到是誰與期限、上傳新版後自動歸還
4 管理者解除別人的簽出
5 留言、提及同事，對方從通知點入並回覆
6 交辦與期限，完成後交辦人收到通知
7 用內文找到文件，點片段直接打開那一頁
8 另一個部門搜尋同樣的字，沒有檔名也沒有片段
9 問一個問題，點出處打開原文；沒有依據時說明找不到
10 編輯服務停擺時，按鈕改為簽出並說明原因
11 只用鍵盤完成搜尋、留言與交辦；390 px 寬度完成搜尋與留言
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 依確認的設計稿實作**。
- [ ] **Step 4: 對照設計稿逐張看截圖**，並檢查文字對比。
- [ ] **Step 5: 測試通過**，與 `tests/spaces.cjs`、`tests/approvals.cjs` 同時執行。
- [ ] **Step 6: Commit** `feat(client): edit together, discuss and search in one place`

### Task 11: 階段驗收與說明

**Files:**
- Modify: `docs/platform.md`、`README.md`、`.github/workflows/test.yml`

- [ ] **Step 1: 同時編輯的壓力測試**：5 個瀏覽器在同一份 DOCX 各輸入 50 段有編號的文字，結束後 250 段都在。重複 3 次。
- [ ] **Step 2: 執行** `scripts/test.sh`、四組瀏覽器流程與 `tests/failover.sh`，預期全部通過。CI 新增的工作與現有工作同時執行。
- [ ] **Step 3: 更新 `docs/platform.md`**：線上編輯、簽出、討論、搜尋、問答的用法，更換正式授權版與多台分流的設定，仍不能做的事。
- [ ] **Step 4: Commit** `docs: explain editing together, discussion and search`

---

## 驗收對照

| 方案的條件 | 證明 |
| --- | --- |
| 兩人同時編輯不遺失內容（階段 3） | 任務 10 情境 1、任務 9 情境 11、任務 11 壓力測試 |
| 無權限者搜不到檔名與片段（階段 3） | 任務 4 `Someone_without_access_finds_neither_name_nor_text`、任務 10 情境 8 |
| 簽出 8 小時自動釋放，管理者可解除（7.2） | 任務 2 |
| 留言可提及人員、設期限、標示完成（7.2） | 任務 3、任務 10 情境 5 與 6 |
| 共編服務中斷時保留內容並改用簽出（第 10 節） | 任務 9 情境 12、任務 10 情境 10 |
| 模型只接收遮罩後且有權看的片段，回答附出處（第 9 節） | 任務 5 |
| 搜尋服務中斷時退回檔名搜尋（第 10 節） | 不適用。索引與文件在同一個資料庫，不會單獨中斷 |
