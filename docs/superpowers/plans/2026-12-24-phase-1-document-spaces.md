# 第一階段：文件空間 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 各部門能在自己的空間上傳、共用、預覽、下載文件與管理版本，檔案先經 Python 檢測才開放，並可由兩台 C# API 同時提供服務。

**Architecture:** C# 模組化核心擁有 PostgreSQL、物件儲存與所有權限判斷。Python 引擎由現有檢測程式搬出，只透過內部 HTTP 領取工作，每次只拿到一個檔案。瀏覽器端是單一 React 應用，由 C# 提供靜態檔。

**Tech Stack:** .NET 10、ASP.NET Core、EF Core 10、PostgreSQL 16、S3 API、Python 3.11、React 18、TypeScript、esbuild、xUnit v3、Testcontainers、Playwright

**Spec:** [重新設計方案](../specs/2026-12-24-enterprise-document-platform-redesign-design.md)（已確認）。本計畫只涵蓋第 12 節的階段 1。

## Global Constraints

- `net10.0`，SDK `10.0.405`（`global.json` 設 `rollForward: latestPatch`）。Python 3.11。PostgreSQL 16。
- NuGet：EF Core、OIDC、OpenApi、ApiDescription.Server、Mvc.Testing、DataProtection.EntityFrameworkCore 皆 `10.0.16`。Npgsql.EntityFrameworkCore.PostgreSQL `10.0.4`、EFCore.NamingConventions `10.0.1`、AWSSDK.S3 `4.1.100.2`、xunit.v3 `4.0.4`、xunit.runner.visualstudio `4.0.2`、Microsoft.NET.Test.Sdk `18.13.0`、Testcontainers.PostgreSql `4.17.0`。
- 權限規則只寫在 `Core/Access`。Python 不得連資料庫、不得判斷權限、不得改變文件狀態。
- 無權限與不存在一律回 404。看得到但不能做才回 403。
- 錯誤回應為 ProblemDetails，另加 `code`（英文代碼）。`detail` 為繁體中文，說明原因與下一步。
- 主鍵為 `Guid.CreateVersion7()`，時間為 UTC `timestamptz`，由 `TimeProvider` 取得。
- 上傳分塊 8 MiB，單檔上限 5 GiB，自動解析上限 8 MiB。超過或不支援的格式至少 L4，需人工查核。
- 最終分級取「使用者指定、檢測結果、上一版」三者最高。
- 非 GET 請求必須帶 `X-TraceCase: 1` 標頭。Cookie 為 HttpOnly、Secure、SameSite=Lax。
- 舊系統（`enterprise/`、`tracecase/`、`web/`）在本階段必須維持可用，現有 126 項 Python 測試持續通過。
- 測試分組並同時執行，每組以一分鐘內為目標。每個任務結束時執行 `scripts/test.sh`（任務 1 建立）。
- 提交訊息沿用 `feat(scope): ...` 格式。

## Review Focus

1. **檔名使用組合字元（NFD）或全形空白**：同一個檔名不可因編碼不同變成兩份文件。→ 任務 4
2. **網路重試造成「完成上傳」送出兩次**：只產生一個版本，兩次回應相同。→ 任務 4
3. **空檔，或實際大小與宣告不符**：在建立版本前拒絕並說明原因，不留下永遠「檢測中」的文件。→ 任務 4
4. **把文件搬出獨立授權的資料夾**：會讓更多人看到，因此只有空間管理者能搬。→ 任務 8
5. **移除空間最後一位管理者**：拒絕，避免空間無人能管理。→ 任務 3

## 與方案的細節差異

| 方案 | 本計畫 | 原因 |
| --- | --- | --- |
| Python 以限時網址直接讀寫物件儲存（5.2） | 改由 `/internal/jobs/{id}/input` 與 `/parts/{n}` 讀寫，須帶當次租約 | 限制更嚴：引擎連儲存區的網路都不必開通 |
| 前端放在 `web/`（5.3） | 放在 `client/` | `web/` 目前由要保留的離線鑑識工具使用 |
| Redis（第 4 節） | 本階段不加入 | 檢測進度用輪詢即可，第二階段做即時通知時再加 |

## 本階段的邊界

以下需要第二階段的簽核引擎，因此本階段**明確拒絕並說明**，不做臨時版本：L4 下載、L5 收件、調降分級、對外分享。其他延後項目：即時通知、共編、簽出、留言、內文搜尋、群組授權與目錄同步（SCIM）、政策管理畫面、稽核雜湊鏈、mTLS、OpenTelemetry。

檢測耗時、RPO 與 RTO 的目標在第五階段以實際數量驗收。正式身分服務（IdP）的連線也在該階段驗證，本階段只測帳號對應規則。

因此本階段適合試用與驗收，**不可存放正式機密文件**。

## File Structure

```text
global.json  TraceCase.slnx  Directory.Build.props
src/TraceCase.Core/
  TraceDb.cs                 DbContext，實體設定
  Fault.cs                   Fault(code, message, status) 例外
  Audit/                     AuditEvent AuditLog
  Directory/                 Person Department Position Duty Session SignIn Organization
  Access/                    Grant AccessPolicy
  Spaces/                    Space Folder SpaceService
  Documents/                 Document Version Upload UploadService DocumentService LevelRules
  Storage/                   ObjectStore（S3）
  Jobs/                      Job JobQueue InternalRunner InspectionOutcome
  Migrations/
src/TraceCase.Api/
  Program.cs                 組態、驗證、錯誤格式、CLI（migrate、admin create）
  Endpoints/                 AuthEndpoints AdminEndpoints SpaceEndpoints UploadEndpoints
                             DocumentEndpoints InternalEndpoints
tests/TraceCase.Tests/       每個模組一個檔案，另有 Fixture.cs
engine/                      由 enterprise/ 搬入的檢測模組，加 worker assess preview policy
tests/test_engine.py
contracts/                   openapi.json、job.schema.json、examples/*.json
client/                      main.tsx api.ts pages/ styles.css
deploy/                      compose.yaml Api.Dockerfile Engine.Dockerfile proxy.conf init.sql
scripts/test.sh
```

---

### Task 1: C# 骨架、資料庫與只能新增的稽核紀錄

**Files:**
- Create: `global.json`、`TraceCase.slnx`、`Directory.Build.props`、`src/TraceCase.Core/{TraceDb,Fault}.cs`、`src/TraceCase.Core/Audit/{AuditEvent,AuditLog}.cs`、`src/TraceCase.Api/Program.cs`、`tests/TraceCase.Tests/{Fixture,AuditTests,HostTests}.cs`、`scripts/test.sh`
- Modify: `.gitignore`（加 `bin/`、`obj/`、`src/TraceCase.Api/wwwroot/assets/`）、`.github/workflows/test.yml`

**Interfaces:**
- Produces:
  - `class Fault(string code, string message, int status = 409) : Exception`
  - `record AuditEntry(Guid? ActorId, string Action, string Result, Guid? SpaceId = null, Guid? DocumentId = null, Guid? VersionId = null, object? Detail = null)`
  - `AuditLog.Append(AuditEntry entry)`：加入目前 `TraceDb` 的變更，由呼叫者的 `SaveChangesAsync` 一起提交
  - `AuditEvent { long Id; DateTimeOffset At; string RequestId; int PolicyRevision; ... AuditEntry 欄位 }`
  - 測試：`Fixture`（xUnit collection fixture，一個 PostgreSQL 容器，每個測試類別由範本建立自己的資料庫）、`Fixture.Api(): WebApplicationFactory<Program>`、`Fixture.Db(): TraceDb`
  - CLI：`dotnet run --project src/TraceCase.Api -- migrate`
  - 端點：`GET /health/live`、`GET /health/ready`（查資料庫）

- [ ] **Step 1: 安裝 .NET SDK 10.0.405 並確認** — `dotnet --version` 輸出 `10.0.405`。安裝前需取得使用者同意。
- [ ] **Step 2: 建立方案與三個專案**，`Directory.Build.props` 設 `Nullable=enable`、`TreatWarningsAsErrors=true`、`ImplicitUsings=enable`。
- [ ] **Step 3: 寫失敗測試**

```csharp
[Fact] public async Task Audit_rows_cannot_be_changed_or_deleted() {
    // Append 一筆 action="test.write" 並提交後：
    await Assert.ThrowsAsync<PostgresException>(() => Sql("update audit_events set result='x'"));
    await Assert.ThrowsAsync<PostgresException>(() => Sql("delete from audit_events"));
    await Assert.ThrowsAsync<PostgresException>(() => Sql("truncate audit_events"));
}
[Fact] public async Task Audit_rolls_back_with_the_business_change();   // 交易回滾後筆數為 0
[Fact] public async Task Ready_returns_503_when_database_is_down();
[Fact] public async Task Fault_becomes_problem_details_with_code();      // content-type application/problem+json，含 code、detail
[Fact] public async Task Writes_without_the_marker_header_return_403();  // code = "marker_required"
```

- [ ] **Step 4: 執行 `dotnet test`**，預期因型別不存在而失敗。
- [ ] **Step 5: 實作**。資料表與欄位用 snake_case。第一個 migration 以 `BEFORE UPDATE OR DELETE` 與 `BEFORE TRUNCATE` 觸發器丟出例外。`deploy/init.sql` 建立 `tracecase_owner`（執行 migration）與 `tracecase_app`（服務使用，對 `audit_events` 只有 SELECT、INSERT）。
- [ ] **Step 6: 建立 `scripts/test.sh`**：同時執行 `dotnet test`、Python 測試（依檔案分成四組）、`npm test`，等全部結束後列出每組結果。任一組失敗即回傳非 0。
- [ ] **Step 7: 執行 `scripts/test.sh`**，預期全部通過。CI 新增同名工作。
- [ ] **Step 8: Commit** `feat(core): establish the .NET host, database and append-only audit log`

### Task 2: 組織、帳號與登入

**Files:**
- Create: `src/TraceCase.Core/Directory/{Person,Department,Position,Session,SignIn,Organization}.cs`、`src/TraceCase.Api/Endpoints/{AuthEndpoints,AdminEndpoints}.cs`、`tests/TraceCase.Tests/{SignInTests,OrganizationTests}.cs`

**Interfaces:**
- Consumes: `AuditLog.Append`、`Fault`
- Produces:
  - `Person { Guid Id; string Login; string Name; string? PasswordHash; string? Issuer; string? Subject; bool Active; Duty Duties; int Failures; DateTimeOffset? LockedUntil }`
  - `[Flags] enum Duty { None=0, PlatformAdmin=1, Security=2, Audit=4, Records=8 }`
  - `Department { Guid Id; Guid? ParentId; string Code; string Name; }`
  - `Position { Guid Id; Guid PersonId; Guid DepartmentId; bool IsManager; PositionKind Kind; DateOnly From; DateOnly? To }`，`enum PositionKind { Primary, Concurrent, Acting }`
  - `SignIn.Password(string login, string password): Task<Session>`、`SignIn.External(string issuer, string subject): Task<Session>`、`SignIn.End(Guid sessionId)`、`SignIn.EndAll(Guid personId)`
  - `HttpContext.PersonId(): Guid`、`RequireDuty(Duty duty)` 端點篩選器
  - 端點：`POST /api/auth/login`、`POST /api/auth/logout`、`POST /api/auth/password`、`GET /api/auth/external`、`GET /api/me`、`GET|POST /api/admin/departments`、`PATCH /api/admin/departments/{id}`、`GET|POST /api/admin/people`、`PATCH /api/admin/people/{id}`、`PUT /api/admin/people/{id}/positions`
  - CLI：`admin create <login>`，從終端機讀密碼

- [ ] **Step 1: 寫失敗測試**

```csharp
// SignInTests
Session_from_one_api_works_on_another();           // A 登入取得 Cookie，B 的 GET /api/me 回 200
Logout_on_one_api_ends_the_session_on_another();   // B 隨後回 401
Disabled_person_loses_access_on_the_next_request();
Changing_password_ends_every_other_session();
Fifth_wrong_password_locks_for_15_minutes();       // 429 code=account_locked，正確密碼也拒絕，時間快轉後可登入
Unknown_login_and_wrong_password_look_identical(); // 狀態、code、detail 完全相同
External_subject_must_be_registered();             // 403 code=not_registered，不自動建帳號
// OrganizationTests
One_person_can_hold_primary_and_acting_positions();
Exactly_one_primary_position_is_required();        // 422 code=primary_position
Department_cannot_become_its_own_descendant();     // 422 code=department_cycle
Admin_cannot_change_own_duties();                  // 403 code=self_change
Stale_edit_is_rejected();                          // 舊 ETag 回 412
```

- [ ] **Step 2: 執行並確認失敗**：`dotnet test --filter "SignInTests|OrganizationTests"`
- [ ] **Step 3: 實作**。密碼用 `PasswordHasher<Person>`，至少 12 字。Cookie 驗證的 `OnValidatePrincipal` 每次查 `sessions`。工作階段 8 小時、閒置 30 分鐘失效。DataProtection 金鑰存資料庫，供多台共用。設定 `Oidc:Authority` 時才啟用 OIDC，`OnTokenValidated` 呼叫 `SignIn.External`。樂觀鎖使用 PostgreSQL `xmin`，以 ETag 傳遞。所有異動寫入稽核，密碼不入紀錄。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(directory): manage departments, positions and sessions shared by every API node`

### Task 3: 空間、資料夾與單一權限模組

**Files:**
- Create: `src/TraceCase.Core/Spaces/{Space,Folder,SpaceService}.cs`、`src/TraceCase.Core/Access/{Grant,AccessPolicy}.cs`、`src/TraceCase.Core/Documents/{Document,Version}.cs`、`src/TraceCase.Api/Endpoints/SpaceEndpoints.cs`、`tests/TraceCase.Tests/{AccessTests,SpaceTests}.cs`

**Interfaces:**
- Consumes: `Person`、`Department`、`Position`
- Produces:
  - `enum SpaceKind { Department, Project, Company, Personal }`、`enum SpaceRole { Viewer=1, Editor=2, Manager=3 }`、`enum PrincipalKind { Person, Department, DepartmentManagers }`
  - `Folder { Guid Id; Guid SpaceId; Guid? ParentId; string Name; bool Restricted; Guid? AccessRootId }`：`AccessRootId` 是自己或最近上層的獨立授權資料夾
  - `Grant { Guid Id; Guid SpaceId; Guid? FolderId; Guid? DocumentId; PrincipalKind Kind; Guid PrincipalId; SpaceRole Role; DateTimeOffset? ExpiresAt; DateTimeOffset? SuspendedAt }`
  - `enum Level { L1=1, L2, L3, L4, L5 }`、`enum Safety { Checking, Available, NeedsReview, Blocked }`
  - `Document { Guid Id; Guid SpaceId; Guid? FolderId; string Name; Guid ResponsibleId; Level Level; int? CurrentVersion; DateTimeOffset? DeletedAt }`
  - `Version { Guid Id; Guid DocumentId; int Number; string? Sha256; long Size; Level? Chosen; Level? Level; Safety Safety; string? Reason; JsonDocument? Findings; string? ObjectKey; int PreviewPages; Guid UploadedById; DateTimeOffset CreatedAt }`
  - `enum DocAction { Read, Edit, Share, ShareOutsideSpace, Manage }`
  - `AccessPolicy.Visible(Guid personId): IQueryable<Document>`
  - `AccessPolicy.RoleIn(Guid personId, Guid spaceId, Guid? folderId): Task<SpaceRole?>`
  - `AccessPolicy.Demand(Guid personId, Guid documentId, DocAction action): Task<Document>`：看不到丟 `Fault("not_found", …, 404)`，權限不足丟 `Fault("forbidden", …, 403)`
  - 端點：`GET|POST /api/spaces`、`GET /api/spaces/{id}/folders`、`POST /api/folders`、`PATCH /api/folders/{id}`、`GET|POST /api/spaces/{id}/grants`、`DELETE /api/grants/{id}`

**權限語意（唯一一份）：**
1. 部門授權涵蓋該部門與所有下層部門的有效職務。`DepartmentManagers` 只涵蓋該部門 `IsManager` 的有效職務。
2. `AccessRootId` 為空時採空間授權。不為空時只採該資料夾的授權。空間的 Manager 在全空間都有效。
3. 文件分享是額外加上的授權，到期或暫停即無效。取所有有效授權的最高角色。
4. 沒有可用版本的文件，只有責任人與該版本上傳者看得到。已刪除的文件不在 `Visible` 內。
5. 任何平台職責都不會帶來文件權限。

- [ ] **Step 1: 寫失敗測試**

```csharp
// AccessTests：財務部、財務部/會計課、人資部各一人，另有平台管理員
[Theory] // 每個 DocAction × 每個身分，期望值寫成表格
Role_matrix(string who, DocAction action, int expectedStatus);
Other_department_gets_404_not_403();
Child_department_inherits_but_parent_does_not_see_child_space();
Moving_a_person_changes_department_access_immediately();
Expired_position_and_expired_share_stop_working_at_the_boundary(); // At == ExpiresAt 時已失效
Restricted_folder_hides_from_space_viewers_but_not_space_managers();
Restricting_a_parent_updates_every_descendant_root();
Platform_admin_cannot_see_documents();
Visible_and_Demand_agree_for_every_person_and_document();          // 隨機產生 200 組授權逐一比對
// SpaceTests
Department_space_starts_with_members_as_editors_and_managers_as_managers();
Personal_space_belongs_to_exactly_one_person();
Last_manager_cannot_be_removed();                                  // 409 code=last_manager
Admin_can_appoint_a_manager_but_not_themselves();                  // 403 code=self_change
Folder_cannot_move_into_its_descendant();                          // 422 code=folder_cycle
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。`Visible` 為單一可組合的 SQL 查詢，`Demand` 由同一組運算式推導，不另寫一份。部門階層用遞迴 CTE。搬移或限制資料夾時，在同一交易更新子樹的 `AccessRootId`。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(access): share department spaces through one permission policy`

### Task 4: 分塊上傳與版本建立

**Files:**
- Create: `src/TraceCase.Core/Storage/ObjectStore.cs`、`src/TraceCase.Core/Documents/{Upload,UploadService}.cs`、`src/TraceCase.Core/Jobs/{Job,JobQueue}.cs`、`src/TraceCase.Api/Endpoints/UploadEndpoints.cs`、`tests/TraceCase.Tests/{StorageTests,UploadTests}.cs`
- Modify: `tests/TraceCase.Tests/Fixture.cs`（加物件儲存容器，以摘要固定 `cgr.dev/chainguard/minio@sha256:e3f3dae77e33e315e56da348d614832c226cd3a8a9600e0b6eb65c083ec5f666`，只供開發與測試）

**Interfaces:**
- Consumes: `AccessPolicy.RoleIn`、`AccessPolicy.Demand`
- Produces:
  - `enum Zone { Q, L1, L2, L3, L4, L5 }`。設定 `Storage:Zones:{Zone}:{Endpoint,Bucket,AccessKey,SecretKey}`
  - `ObjectStore.Begin(Zone, string key)`、`.PutPart(...)`、`.Complete(...)`、`.Abort(...)`、`.Open(Zone, string key): Task<Stream>`、`.Write(Zone, string key, Stream): Task<string sha256>`、`.Delete(Zone, string key)`
  - `enum JobKind { Finalize, Inspect, Release, Preview }`、`Job { Guid Id; JobKind Kind; Guid VersionId; JobState State; int Attempt; Guid? Lease; DateTimeOffset? LeaseUntil; DateTimeOffset AvailableAt; int PolicyRevision; string? Error }`
  - `JobQueue.Add(JobKind kind, Guid versionId)`：與呼叫者同一交易
  - 端點：
    - `POST /api/uploads` `{spaceId, folderId?, documentId?, baseVersion?, name, size, level?}` → `{id, chunkSize, received:[]}`
    - `GET /api/uploads/{id}`、`PUT /api/uploads/{id}/chunks/{n}`（從 1 起）
    - `POST /api/uploads/{id}/complete` `{sha256?}` → `{documentId, versionId, number, safety:"Checking"}`

- [ ] **Step 1: 寫失敗測試**

```csharp
Upload_resumes_on_another_api_after_a_dropped_chunk();    // A 傳 1、3，B 查 received==[1,3] 後補 2 並完成
Retrying_a_chunk_replaces_it();
Completing_twice_returns_the_same_version();              // versions 筆數為 1
Empty_file_is_refused();                                  // 422 code=empty_file，不建立文件
Declared_size_must_match_received_bytes();                // 422 code=size_mismatch
Over_5_GiB_is_refused_before_any_chunk();                 // 413 code=too_large
Name_is_stored_in_NFC_and_trimmed();                      // "e\u0301.txt" 與 "é.txt" 視為同名
Bad_names_are_refused();                                  // "../a"、"a/b"、控制字元、181 字：422 code=bad_name
Same_name_in_folder_offers_new_version();                 // 409 code=name_exists；看得到既有文件才附 documentId
Stale_base_version_conflicts();                           // 409 code=version_conflict
Second_version_waits_for_the_first_check();               // 409 code=version_pending
Viewer_cannot_upload();                                   // 403
Someone_elses_upload_is_404();
Choosing_L5_is_refused_in_this_phase();                   // 422 code=l5_not_available
Version_and_job_commit_together();                        // 強制 JobQueue.Add 失敗時沒有 version
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。每個分塊對應一個 S3 multipart part，part 的 ETag 存在 `upload_parts`。同名檢查用 `UNIQUE NULLS NOT DISTINCT (space_id, folder_id, lower(name)) WHERE deleted_at IS NULL`。`complete` 鎖定文件列後配發版號，並加入 `Finalize` 工作。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(documents): accept resumable uploads into quarantine`

### Task 5: 工作契約與內部執行器

**Files:**
- Create: `contracts/job.schema.json`、`contracts/examples/{claim-inspect,claim-preview,done-inspect-ok,done-inspect-blocked,done-inspect-opaque,done-preview,fail}.json`、`src/TraceCase.Core/Jobs/{InspectionOutcome,InternalRunner}.cs`、`src/TraceCase.Core/Documents/LevelRules.cs`、`src/TraceCase.Api/Endpoints/InternalEndpoints.cs`、`tests/TraceCase.Tests/{JobTests,OutcomeTests,ContractTests}.cs`

**Interfaces:**
- Consumes: `JobQueue.Add`、`ObjectStore`
- Produces:
  - `JobQueue.Claim(JobKind[] kinds, TimeSpan wait): Task<Job?>`、`.Beat(Guid id, Guid lease)`、`.Fail(Guid id, Guid lease, string code, bool retry)`。租約 120 秒，最多三次
  - `record Policy(int Revision, string[] Terms, double Threshold, Level Hold, string PublicPrefix, bool RequireAntivirus)`，讀自設定 `Policy`。預設值沿用現行 `governance.Rules`：`0.90`、`L5`、空字串
  - `record InspectResult(string Verdict, Level Level, Dictionary<string,int> Fields, string Method, string Antivirus, bool DisplayOnly, string? DisplayDigest, string? Reason)`，`Verdict` 為 `ok|opaque|blocked`
  - `record PreviewResult(int Pages, string? Notice)`
  - `InspectionOutcome.Apply(Job job, InspectResult result): Task`
  - 內部端點（只在 8081 埠，Bearer `Engine:Token`，其餘須帶 `X-Lease`）：`POST /internal/jobs/claim`、`POST /internal/jobs/{id}/{beat|done|fail}`、`GET /internal/jobs/{id}/input`、`PUT /internal/jobs/{id}/parts/{n}`（JSON，上限 8 MiB，n 為 1–100）

領取回應的格式（`Level` 一律序列化為 `"L1"`–`"L5"`，欄位為 camelCase，沒有工作時回 204）：

```json
{"id":"…","kind":"inspect","schema":1,"lease":"…",
 "input":{"url":"/internal/jobs/…/input","sha256":"…","size":48211,"name":"合約.docx"},
 "policy":{"revision":12,"terms":[],"threshold":0.9,"hold":"L5","publicPrefix":""},
 "scan":null}
```

`kind` 為 `preview` 時，`scan` 帶入該版本的 `InspectResult`。`done` 的內容為 `{"result": InspectResult | PreviewResult}`，`fail` 為 `{"code":"…","retry":true}`。

**狀態轉換：**

| 事件 | 結果 |
| --- | --- |
| `Finalize`（C#） | 串流計算 SHA-256，與用戶端摘要不符則 `Blocked(hash_mismatch)`，相符則排 `Inspect` |
| `Inspect` 回報 `ok` | 排 `Release`。若最終分級達到 `Hold` 門檻，改為 `NeedsReview` |
| `Inspect` 回報 `opaque` | `NeedsReview`，分級至少 L4 |
| `Inspect` 回報 `blocked` | `Blocked(reason)`，刪除隔離檔 |
| 回報的政策版次過期 | 作廢，以新版次重排 `Inspect` |
| `RequireAntivirus` 且 `antivirus="off"` | 視為 `dependency_unavailable` |
| 失敗代碼 `dependency_unavailable` | 停在 `Checking`，間隔 5 秒到 5 分鐘遞增重試，不計次數 |
| 其他原因失敗三次 | `NeedsReview(inspection_failed)` |
| `Release`（C#） | 複製到分級區、回讀核對 SHA-256、設為 `Available`、更新 `CurrentVersion` 與 `Level`、排 `Preview`（人工查核放行的檔案除外，不提供預覽），提交後刪除隔離檔 |
| 新版分級高於前一版 | 同一交易暫停該文件所有分享 |

- [ ] **Step 1: 寫失敗測試**

```csharp
// JobTests
Two_workers_never_hold_the_same_job();              // 20 個工作、8 個並行領取者，無重複
Expired_lease_is_reassigned_and_the_old_report_is_refused(); // 舊租約 409 code=lease_lost
Input_and_parts_require_the_current_lease();
Internal_routes_are_404_on_the_public_port();
Wrong_engine_token_is_401();
// OutcomeTests：狀態轉換表每列一個測試，另加
Final_level_is_the_highest_of_chosen_detected_previous();    // Theory
Blocked_new_version_leaves_the_current_version_readable();
Corrupted_copy_is_never_released();                 // 分級區回讀摘要不同時保持 Checking 並重試
Raising_the_level_suspends_shares();
// ContractTests
Every_example_round_trips_strictly();               // UnmappedMemberHandling.Disallow，重新序列化後相等
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。領取使用 `FOR UPDATE SKIP LOCKED`。`InternalRunner` 是 `BackgroundService`，以相同佇列處理 `Finalize` 與 `Release`。它每小時清除逾 24 小時未完成的上傳，用 PostgreSQL advisory lock 確保只有一台執行。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(jobs): lease inspection work and release verified versions`

### Task 6: 把檢測模組搬成獨立的 Python 引擎

**Files:**
- Move: `enterprise/{inspection,fileguard,dlp,screen,media,office}.py` → `engine/`
- Create: `engine/__init__.py`、`engine/errors.py`、`engine/preview.py`
- Modify: `enterprise/{answers,catalog,deployment,desktop,governance,intake,ledger,reader,retrieval,security,server,workflow_graph,workflow_ops,workflows}.py`、`benchmarks/labeled.py`、`tests/{test_cloud,test_governance,test_operations,test_preview}.py`、`Dockerfile`、`.dockerignore`

**Interfaces:**
- Produces:
  - `engine.errors.Rejected`（原 `enterprise.ledger.Rejected`，`ledger` 改為匯入同一個類別）
  - `engine.preview.table_page(masked, ext, page)`、`engine.preview.page_image(name, body, page, policy)`（由 `enterprise/reader.py` 搬入，簽名不變）
  - 其餘函式名稱與簽名不變，例如 `engine.inspection.inspect(name, body, ...)`、`engine.dlp.analyze(raw, policy, *, use_service=True)`

這是純搬移，行為不變。舊系統改為從 `engine` 匯入，檢測程式只存在一份。

- [ ] **Step 1: 寫失敗測試** `tests/test_engine.py`

```python
def test_engine_has_no_database_or_storage_dependency(self):
    code = "import sys, engine.inspection, engine.dlp, engine.preview, engine.media; print(' '.join(sys.modules))"
    loaded = subprocess.check_output([sys.executable, "-c", code], text=True).split()
    self.assertFalse({"sqlalchemy", "boto3", "enterprise"} & set(loaded))
```

- [ ] **Step 2: 執行** `python -m unittest tests.test_engine`，預期 `No module named 'engine'`。
- [ ] **Step 3: 以 `git mv` 搬移並更新匯入**。`inspection.py` 子程序的模組名稱改為 `engine.inspection`。測試中的 `patch("enterprise.dlp…")`、`enterprise.media…`、`enterprise.office…`、`enterprise.fileguard…` 改為 `engine.…`，`enterprise.reader.inspect` 改為 `engine.preview.inspect`。`Dockerfile` 加 `COPY engine/ engine/`，`.dockerignore` 加 `!engine/` 與 `!engine/**`。
- [ ] **Step 4: 確認沒有遺漏**：`git grep -nE 'enterprise[./](inspection|fileguard|dlp|screen|media|office)\b' -- ':!docs'` 沒有輸出。
- [ ] **Step 5: 執行全部 Python 測試**，預期原有 126 項加新增測試全部通過，且 `docker build .` 成功。
- [ ] **Step 6: Commit** `refactor(engine): separate file inspection from the document database`

### Task 7: 引擎工作程序：檢測與預覽

**Files:**
- Create: `engine/{worker,assess,policy}.py`、`engine/requirements.txt`、`deploy/Engine.Dockerfile`
- Modify: `engine/preview.py`、`tests/test_engine.py`

**Interfaces:**
- Consumes: 任務 5 的契約與 `contracts/examples/`、任務 6 的模組
- Produces:
  - `engine.policy.Policy(BaseModel)`：`revision, terms, threshold, hold, public_prefix`
  - `engine.assess.assess(name: str, file: BinaryIO, size: int, policy: Policy) -> dict`，符合 `InspectResult`
  - `engine.preview.pages(name: str, body: bytes, scan: dict, policy: Policy) -> Iterator[dict]`，每頁為 `{mode, text, rows, image, notice}`，`mode` 為 `page|image|table|text|masked`
  - `python -m engine.worker`，環境變數 `TRACECASE_API`、`TRACECASE_ENGINE_TOKEN`

- [ ] **Step 1: 寫失敗測試**

```python
def test_examples_match_the_schema(self): ...          # contracts/examples/*.json 全部通過 jsonschema
def test_plain_text_is_L2_ok(self): ...
def test_salary_csv_is_L4_and_masked(self): ...        # 預覽含 "•"，不含原始金額
def test_private_key_is_blocked_as_secret(self): ...   # verdict=blocked, reason=secret
def test_company_term_is_blocked_as_restricted(self): ...
def test_unparseable_known_format_is_blocked(self): ...# reason=unreadable
def test_infected_file_is_blocked_as_malware(self): ...
def test_large_or_unknown_format_is_opaque_L4(self): ...   # 8 MiB + 1，以及 .zip
def test_antivirus_outage_asks_for_retry(self): ...    # fail(code="dependency_unavailable", retry=True)
def test_office_is_converted_once_for_all_pages(self): ... # office.request 只呼叫一次
def test_text_over_48000_chars_yields_no_pages(self): ...  # pages=0，附 notice，不視為失敗
def test_checksum_mismatch_never_reaches_the_parser(self): ...
def test_worker_beats_while_a_slow_job_runs(self): ...
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。`assess` 合併現有 `Ledger.assess` 與 `Admissions.receive` 的判定順序：防毒 → 格式與大小 → 解析 → 憑證 → 機密詞、指令與 `hold` 門檻。輸入先寫入暫存檔並核對 SHA-256。Office 只轉一次 PDF，再逐頁呼叫 `page_image`。L3 以上與含敏感欄位者只輸出遮罩文字。頁數上限 100。紀錄檔不得含檔名、內文或命中字串。
- [ ] **Step 4: 建立映像**：只含 `engine/` 與 `guard/{__init__,fusion,ollama}.py`，非特權帳號、唯讀根目錄、tmpfs 暫存，沒有資料庫與儲存區的環境變數。
- [ ] **Step 5: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 6: Commit** `feat(engine): inspect and render documents from leased jobs`

### Task 8: 清單、預覽、下載、分享與人工查核

**Files:**
- Create: `src/TraceCase.Core/Documents/DocumentService.cs`、`src/TraceCase.Api/Endpoints/DocumentEndpoints.cs`、`tests/TraceCase.Tests/{DocumentTests,DownloadTests,ClearanceTests,ListingSpeedTests}.cs`、`contracts/openapi.json`（建置時產生）

**Interfaces:**
- Consumes: `AccessPolicy.Visible`、`AccessPolicy.Demand`、`ObjectStore.Open`、`JobQueue.Add`
- Produces（端點）：
  - `GET /api/documents?spaceId&folderId&q&scope=shared|recent|trash&cursor` → `{items:[…], next}`，每頁 50 筆，`q` 比對檔名
  - `GET /api/documents/{id}` → 文件、版本、`actions:["read","edit","share","download",…]`。前端只依 `actions` 顯示按鈕
  - `PATCH /api/documents/{id}` `{name?, folderId?, responsibleId?}`、`DELETE /api/documents/{id}`、`POST /api/documents/{id}/restore`
  - `GET /api/versions/{id}/pages/{n}` → 頁面 JSON 加 `watermark`
  - `POST /api/versions/{id}/download` `{purpose?}` → 檔案串流
  - `GET|POST /api/documents/{id}/shares`、`DELETE /api/grants/{id}`、`POST /api/grants/{id}/resume`
  - `GET /api/reviews`、`POST /api/versions/{id}/clearance` `{approve, note}`（需 `Security` 職責）
  - `GET /api/documents/{id}/events`（需 Edit）、`GET /api/audit?from&to&actor&cursor`（需 `Audit` 職責）

- [ ] **Step 1: 寫失敗測試**

```csharp
// DocumentTests
Every_document_route_is_404_for_another_department();  // 由路由表列舉所有 /api/documents 與 /api/versions 端點
Uploader_sees_checking_but_colleagues_do_not();
Share_survives_a_new_version();
Editor_can_share_only_with_space_members();            // 403 code=share_outside_space
Resuming_a_suspended_share_needs_the_responsible_person();
Moving_out_of_a_restricted_folder_needs_a_manager();   // 403 code=wider_access
Deleted_document_restores_with_its_versions();
Preview_is_refused_unless_available();                 // Checking、NeedsReview、Blocked
Paging_has_no_gaps_or_repeats_while_rows_are_added();
// DownloadTests
L1_and_L2_download_directly();
L3_requires_a_purpose();                               // 422 code=purpose_required
L4_and_L5_are_refused_with_an_explanation();           // 403 code=approval_required
Viewers_get_only_the_current_version();                // 舊版本需 Edit
Revoked_mid_transfer_stops_the_stream();               // 稽核為 download.interrupted 並含已送位元組數
Completed_download_records_exact_bytes();
Tampered_object_is_never_sent();                       // 分段前先驗摘要，409 code=integrity
Unicode_file_name_survives_the_header();
// ClearanceTests
Uploader_cannot_clear_own_file();                      // 403 code=self_review
Clearing_releases_to_L4_and_records_the_note();
Reviewer_sees_metadata_but_not_content();
// ListingSpeedTests（10 萬份文件、1,000 人，由 generate_series 建立）
Listing_and_search_p95_under_500_ms();                 // 各 50 次
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。游標為 `(updated_at, id)`。檔名搜尋用 `pg_trgm` 索引。下載前以串流驗證整檔摘要，傳送時每 16 MiB 重新呼叫一次 `Demand`。浮水印為「姓名 · 文件編號 · 版本 · 時間」。開啟預覽、下載起訖、分享與查核都寫稽核。
- [ ] **Step 4: 測試通過**，再執行 `scripts/test.sh`。
- [ ] **Step 5: Commit** `feat(documents): browse, preview, share and download with audited access`

### Task 9: 使用者介面

**Files:**
- Create: `client/{main.tsx,api.ts,schema.d.ts,styles.css,tsconfig.json}`、`client/pages/{Login,Home,Files,Document,Admin,Reviews}.tsx`、`client/{UploadTray,PersonPicker}.tsx`、`src/TraceCase.Api/wwwroot/index.html`、`tests/client.test.mjs`、`tests/spaces.cjs`
- Modify: `package.json`（`build:client`、`types:client`，新增 `openapi-typescript 7.13.0`）

**Interfaces:**
- Consumes: `contracts/openapi.json`
- Produces: `api.ts` 的 `request(method, path, body?)`（自動加標頭，錯誤轉為 `{code, detail}`）、`upload(file, target, onProgress)`（三個分塊並行、失敗重試、可續傳）

**畫面：**

| 頁面 | 內容 |
| --- | --- |
| 導覽 | 首頁、文件、管理。簽核與搜尋在後續階段加入，本階段不顯示空頁面 |
| 首頁 | 我上傳中的檔案、最近文件、待我查核（有職責者） |
| 文件 | 左側空間與資料夾樹，中間清單，可拖曳上傳到目前資料夾。`Checking` 時每 3 秒更新 |
| 文件頁 | 左側預覽，右側分頁為版本、權限、紀錄。右上角一個主要按鈕：可編輯者為「上傳新版」，檢視者為「下載」 |
| 管理 | 部門與人員、空間成員、人工查核、稽核查詢，依職責顯示 |

- [ ] **Step 1: 使用 frontend-design 技能**確定視覺方向。沿用現有品牌標誌與綠色主色。
- [ ] **Step 2: 寫失敗測試**。`tests/client.test.mjs` 先以 esbuild 轉譯 `api.ts`，再驗證分塊計算（0、8 MiB、8 MiB+1）、只補傳缺少的分塊、錯誤轉換。`tests/spaces.cjs` 以 Playwright 執行：

```text
1 財務人員登入，拖曳兩份檔案，清單先出現「檢測中」再變「可用」
2 開啟文件、翻頁、上傳新版，版本分頁顯示 v2
3 分享給人資部。人資人員登入後可開啟，但看不到財務部空間
4 總務人員直接開文件網址，看到「找不到文件」
5 含私鑰的檔案顯示攔截原因與下一步
6 同名上傳時可選「上傳為新版本」
7 只用鍵盤完成登入、開啟文件與分享
8 375 px 寬度沒有橫向捲動
```

- [ ] **Step 3: 執行並確認失敗**
- [ ] **Step 4: 實作**。路由用 History API，不加路由套件。樣式含可見焦點，對比至少 4.5:1，狀態不只用顏色表示。
- [ ] **Step 5: 建置並測試通過**：`npm run build:client && npm test`，再執行 `BROWSER_CHANNEL=chrome node tests/spaces.cjs`。CI 檢查重新產生的 `schema.d.ts` 沒有差異。
- [ ] **Step 6: 在瀏覽器親自走一次八個情境並截圖。**
- [ ] **Step 7: Commit** `feat(client): add shared spaces, document pages and administration`

### Task 10: 部署環境與階段驗收

**Files:**
- Create: `deploy/{compose.yaml,Api.Dockerfile,proxy.conf,init.sql,up.sh}`、`tests/failover.sh`、`docs/platform.md`
- Modify: `README.md`（頂部加入新平台入口與狀態）、`.github/workflows/test.yml`

**Interfaces:**
- Consumes: 前九項任務的全部產出
- Produces: `deploy/up.sh`（產生密碼檔、啟動並等待就緒），入口 `http://127.0.0.1:8096`，不影響舊系統的 8095

服務：`postgres`、`objects`、`migrate`（一次性）、`api1`、`api2`、`proxy`（nginx）、`engine`、`preview`（沿用 `ops/Preview`）。只有 `proxy` 對本機開放。

- [ ] **Step 1: 寫失敗測試** `tests/failover.sh`

```text
1 上傳 40 MiB 檔案，傳到一半時停止 api1，上傳完成且 SHA-256 相同
2 原工作階段不需重新登入
3 重啟 api1 並停止 api2，仍可列出與下載
4 檢測中停止 engine，文件停在「檢測中」；重啟後變為「可用」
5 從 proxy 存取 /internal/jobs/claim 得到 404
6 從 engine 容器無法連到 postgres 與 objects
```

- [ ] **Step 2: 執行並確認失敗**
- [ ] **Step 3: 實作**。以兩個 Docker 網路分隔 engine 與資料層。proxy 對 GET 與分塊 PUT 啟用換機重試，其他請求不重送。
- [ ] **Step 4: 執行** `tests/failover.sh` 與 `tests/spaces.cjs`（對 8096），預期全部通過。
- [ ] **Step 5: 撰寫 `docs/platform.md`**：啟動、建立首位管理員、角色說明、本階段限制（含「不可存放正式機密文件」）。
- [ ] **Step 6: 執行 `scripts/test.sh` 與 `/code-review`**，修正發現的問題。
- [ ] **Step 7: Commit** `feat(deploy): run two API nodes behind one entrance and verify failover`

---

## 驗收對照

| 方案的階段 1 條件 | 證明 |
| --- | --- |
| 兩個部門能共用與隔離文件 | 任務 3 `Role_matrix`、任務 9 情境 3 與 4 |
| 兩台 API 同時運作，關掉一台不中斷 | 任務 10 `failover.sh` 1–3 |
| 跨部門負向測試全過 | 任務 8 `Every_document_route_is_404_for_another_department` |
| 檢測停擺時不自動放行（第 9 節） | 任務 5 轉換表、任務 10 情境 4 |
| 清單 P95 低於 500 ms（第 10 節） | 任務 8 `ListingSpeedTests` |

任務順序：1 → 2 → 3 → 4 → 5 → 8 → 9 → 10。任務 6 可獨立進行，任務 7 需要 5 與 6。
