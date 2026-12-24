# 第四階段「治理」實作計畫

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 文件從生效到銷毀都有人負責、有期限、有證據：到期複審、保存期限、法務保留、封存與銷毀、交接、可驗證的稽核鏈、資安中心與個人憑證簽章。

**Architecture:** 新規則放在 `src/TraceCase.Core/Governance` 與 `src/TraceCase.Core/Security`。銷毀沿用簽核引擎，其他管理動作由服務加上稽核完成。法務保留同時由程式與資料庫觸發程序把關，程式有漏洞時仍刪不掉。稽核鏈由背景工作逐筆串接，每日摘要用公司憑證簽章，存入有 Object Lock 的儲存區。

**Tech Stack:** 沿用前三階段：.NET 10、EF Core 10、PostgreSQL 16、S3（MinIO）、Python 3.11、pyHanko、React 18。不新增套件。

**Spec:** [重新設計方案](../specs/2026-12-24-enterprise-document-platform-redesign-design.md) 6.2、7.3、7.4、7.5、8、9、12

## Global Constraints

- 驗收條件（原文）：「保留中的文件無法以任何途徑刪除。稽核鏈能偵測刪改」。
- 介面與錯誤訊息一律繁體中文，說明原因與下一步。`Fault(code, message, status)`；看不到的項目回 404。
- `AccessPolicy` 是唯一的權限判斷處；`Lifecycle` 是唯一改變版本階段之處。職責（Duty）不給文件內容。
- 每個改變都在同一個交易寫入 `AuditLog`。日期以 `OrganizationCalendar` 為準。
- 所有修改帶 `If-Match`（有 `Revision` 的資料）與 `X-TraceCase: 1`。
- Python 不接觸私鑰、資料庫與外部網路。
- 列表與權限查詢 P95 < 500 ms。
- 青玉明亮風格與楷體標題照既有設計稿。

## 不在這一階段

- **L5 收件**：要有公司的 KMS 才能做到「每版本獨立金鑰」，沒有選定前維持關閉。
- 流程畫布、行為分析模型：方案保留概念，這一階段用固定規則告警。

## Review Focus

1. 法務保留在銷毀案核准之後、執行之前才設定：檔案必須留下，案件要能看出原因。
2. 稽核事件較晚提交（交易時間長）：不可漏串，也不可誤報為竄改。
3. 停權者是某空間唯一的管理者或沒有主管：交接仍要有人看得到。
4. 文件從未生效、只有草稿，或類型沒有保存期限：畫面與銷毀規則要有明確答案。
5. 銷毀做到一半伺服器停掉：再跑一次要能完成，證明只有一份。

---

### Task 1: 保存期限、法務保留與封存

**Files:** Create `Governance/Retention.cs`、`Governance/LegalHold.cs`、`Governance/HoldService.cs`；Modify `Documents/DocumentType.cs`、`Documents/Document.cs`、`Documents/DocumentService.cs`、`Access/AccessPolicy.cs`、`TraceDb.cs`；Create `Endpoints/GovernanceEndpoints.cs`；Test `GovernanceTests.cs`

**Interfaces:**
- `DocumentType.RetentionYears:int?`、`RetentionFrom:{Effective,Retired}`、`ReviewMonths:int?`；`DocumentTypeInput` 同名欄位。
- `Document.ArchivedAt`、`DestroyedAt`、`NextReviewOn:DateOnly?`。
- `LegalHold{Id, Name, Reason, CreatedById, At, ReleasedAt, ReleasedById, ReleaseNote}`、`HeldDocument{HoldId, DocumentId}`。
- `Retention.Until(DocumentType?, IReadOnlyList<Version>) -> DateOnly?`、`Retention.DemandFree(TraceDb, Guid documentId)`（`legal_hold`）、`HoldService.Place/Add/Release`。

規則：
- 建立與解除保留由 `Duty.Records` 執行；解除需填原因。加入文件以文件代碼或搜尋文管可見的中繼資料（名稱、空間、類型），不給內容。
- 曾經生效的受控文件不能移到回收桶（`retained`），改用廢止、封存、銷毀。
- 保留中：不能刪除、銷毀、換類型、縮短適用的保存期限。可以繼續閱讀與編輯，舊版本都還在。
- 資料庫觸發程序：有未解除保留時，拒絕 `documents` 的 `deleted_at`、`destroyed_at` 由空變有值，拒絕刪除 `documents`、`versions`、`renditions`、`held_documents`，並拒絕清空 `versions.object_key`。
- 封存：管理者對沒有生效中、待生效、審核中版本的受控文件執行；封存後 `Demand(Edit)` 回 `archived`；可解除封存。

- [ ] 測試：`Held_document_cannot_be_deleted_by_the_app_or_by_sql`、`A_released_hold_frees_it_unless_another_holds_it`、`A_document_that_was_in_force_cannot_go_to_the_bin`、`Only_records_staff_hold_and_they_never_get_content`、`An_archived_document_is_read_only`、`Retention_counts_from_the_chosen_day`（含從未生效、無期限）
- [ ] 跑測試確認失敗 → 實作與 migration `Governance` → 通過 → Commit

### Task 2: 銷毀

**Files:** Create `Governance/Destruction.cs`；Modify `Approvals/Approval.cs`（`ApprovalKind.Destroy`）、`Approvals/Outcomes.cs`、`Jobs/Job.cs`（`JobKind.Destroy`）、`Jobs/JobRunner.cs`、`ApprovalService.Retry`、`ObjectStore.List`（超過 1,000 個時分頁）；Test `DestructionTests.cs`

**Interfaces:**
- `DestroyOutcome : IApprovalOutcome`；`Destruction.Run(jobId, lease, stop)`；`DestructionCertificate{Id, Number, DocumentId, ApprovalId, Name, Type, Space, At, Versions(json: number, sha256, size, uploadedAt), Reason}`。

規則：
- 可申請：受控文件已封存且保存期滿；一般文件在回收桶滿 30 天。都不可在保留中。申請人是空間管理者。
- 因申請時文件可能在回收桶，`Submit` 對銷毀改以 `AccessPolicy.Restorable`／`Demand` 判斷，簽核人只看中繼資料。
- 預設流程：部門主管 → 文管職責。
- 執行順序：交易內再查保留 → 刪除所有版本的原檔、預覽、定稿、簽章檔 → 逐一確認已不存在 → 同一交易清空物件鍵與頁數、刪除搜尋段落與留言內容、撤銷分享與對外連結、寫入證明、`DestroyedAt`。刪除先於寫入，可以重跑。
- 核准後才被保留：案件進入 `Failed`，問題 `legal_hold`，檔案不動。
- 證明註明：「備份中的副本會在備份週期到期時清除。」天數由 `Governance:BackupDays`（預設 35）決定。

- [ ] 測試：`Every_copy_is_gone_and_the_digests_remain`（直接列出所有儲存區）、`A_hold_after_the_approval_still_wins`、`Running_twice_makes_one_certificate`、`Too_early_or_held_cannot_be_requested`、`A_destroyed_document_is_gone_from_lists_search_and_bin`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 3: 到期複審

**Files:** Create `Governance/Reviews.cs`；Modify `Documents/Publishing.cs`、`Jobs/JobRunner.cs`（每小時）、`Notices/*`；Test `PeriodicReviewTests.cs`

**Interfaces:** `Reviews.Confirm(actor, documentId, note)`（續用，責任人或管理者）、`Reviews.Remind()`；通知 `ReviewDue`、`ReviewOverdue`；`GET /api/reviews/due`。

規則：生效日加週期算出 `NextReviewOn`；30 天前與逾期當天各通知責任人一次，責任人停權時通知其主管；續用從今天重新起算並寫稽核；廢止清空。

- [ ] 測試：`The_responsible_person_is_told_once_before_and_once_when_late`、`Confirming_starts_the_next_period`、`Changing_the_cycle_changes_open_dates`、`A_person_who_left_does_not_swallow_the_reminder`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 4: 離職與調職交接

**Files:** Create `Governance/Handovers.cs`；Modify `Directory/Organization.cs`；Test `HandoverTests.cs`

**Interfaces:** `Handover{Id, PersonId, DepartmentId?, Kind(Left, Moved), CreatedAt, DoneAt, DoneById, SuccessorId}`；`Handovers.Open/For(actor)/Assign(actor, id, successorId)`；`GET /api/handovers`、`POST /api/handovers/{id}`。

規則：
- 停權時建立 `Left`；主要部門改變且在舊部門空間仍有責任文件時建立 `Moved`。
- 處理人：舊部門的主管，往上找；都沒有時是 `Duty.Records`。看得到文件名稱與數量，看不到內容。
- 指定接手人：責任文件轉給對方（必須能編輯該位置，否則列出缺權限的空間並拒絕）；`Left` 的個人空間給接手人管理權；簽出與未完成交辦一併轉移或釋放。
- 重新啟用帳號時，未完成的 `Left` 取消。

- [ ] 測試：`Turning_an_account_off_lists_what_is_left_for_the_manager`、`The_successor_takes_over_documents_and_the_personal_space`、`Nobody_else_may_assign_and_the_manager_sees_no_content`、`Without_a_manager_records_staff_see_it`、`Moving_department_hands_over_only_the_old_places`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 5: 稽核鏈

**Files:** Create `Audit/AuditChain.cs`、`Audit/AuditExport.cs`；Modify `Storage/ObjectStore.cs`（`PutLocked`、稽核儲存區）、`Commands.cs`（`verify-audit`）、`Signing/CompanySigner.cs`（分離式 CMS 簽章共用）；Test `AuditChainTests.cs`

**Interfaces:**
- `AuditLink{Position, EventId, Hash}`、`AuditSeal{Day, Position, Hash, Count, ObjectKey, SignedAt}`，兩張表對 `tracecase_app` 只能新增。
- `AuditChain.Extend()`、`Verify() -> AuditCheck(Ok, Position, Problem)`、`Seal()`；`AuditExport.Push()`。

規則：
- 鏈的順序是 `Position`，不是事件編號，所以晚提交的事件照樣接上。每筆 `Hash = SHA256(前一筆 Hash ‖ 事件的固定欄位 JSON)`。
- 每分鐘延伸一次（單節點鎖）；每日核對全鏈、簽章並寫入 `tracecase-audit`，保留模式 COMPLIANCE，`Audit:LockDays` 預設 2555。
- 核對失敗：通知稽核與資安，開立案件，不再簽當日摘要。沒有公司憑證時仍寫入摘要，但標示未簽章。
- SIEM：設定 `Siem:Url` 時以 NDJSON 逐批送出，記錄已送位置，失敗不遺漏、可能重送，每筆帶位置供去重。

- [ ] 測試：`Changing_deleting_or_inserting_an_event_is_found`（資料庫擁有者停用觸發程序後直接改）、`Cutting_the_end_is_found_by_the_sealed_summary`、`An_event_that_commits_late_is_still_linked`、`Two_servers_make_one_chain`、`A_sealed_summary_cannot_be_deleted`、`Export_repeats_but_never_skips`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 6: 資安中心與分級政策

**Files:** Create `Security/Cases.cs`、`Security/Alerts.cs`、`Security/LevelPolicy.cs`；Modify `Documents/LevelRules.cs` 與四個使用處；Create `Endpoints/SecurityEndpoints.cs`；Test `SecurityTests.cs`

**Interfaces:**
- `SecurityCase{Id, Number, Kind, SubjectId?, DocumentId?, Detail, State(Open, Review, Closed), OwnerId?, OpenedAt, Conclusion?, ClosedById?, ReviewedById?}`、`CaseNote`。
- `LevelPolicy{Revision, Terms(json), State(Proposed, Active, Rejected, Superseded), ProposedById, DecidedById, Reason}`；`LevelPolicies.Current()`、`Download(Level)`。

規則：
- 告警：一小時內同一人下載超過 `BulkDownloads`（預設 50）、在 `NightFrom`–`NightTo`（22–6）下載 L3 以上、同帳號 15 分鐘內登入失敗達鎖定、稽核鏈異常。同一人同類告警 24 小時內只開一案，數量往上加。
- 結案需另一位資安或稽核人員覆核。
- 可調整：L1–L3 的下載方式、下載許可分鐘數、告警門檻。L4 固定要核准，L5 固定不開放。提出人與核准人必須不同，核准人需 `Duty.Audit` 或另一位 `Duty.Security`。立即生效，舊版保留。

- [ ] 測試：`Many_downloads_open_one_case_and_it_grows`、`Night_downloads_of_sensitive_files_are_reported`、`Closing_needs_a_second_person`、`A_policy_needs_two_people_and_applies_at_once_on_both_servers`、`L4_can_never_be_direct`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 7: 個人憑證簽章與長期驗證

**Files:** Create `Signing/PersonalSigning.cs`、`Signing/LongTerm.cs`、`engine/extend.py`；Modify `Documents/DocumentType.cs`（`S3`）、`Signing/SealOutcome.cs`、`Signing/Rendition.cs`、`engine/verify.py`、`engine/worker.py`、契約；Test `PersonalSigningTests.cs`、`tests/test_personal.py`

作法：平台碰不到員工的憑證卡，所以簽署人**下載定稿、用自己的憑證軟體簽、再上傳**。引擎檢查，C# 決定。

**Interfaces:**
- `PersonCertificate{PersonId, Thumbprint, Subject, NotAfter}`，由平台管理員登錄公開憑證；信任根由 `Signing:PersonalRootsPath` 設定。
- `PersonalSignature{RenditionId, Order, PersonId, Sha256, Key, Thumbprint, SignedAt}`。
- `PublishTerms.Signers: Guid[]`（1–5 人，依序）。`JobKind.VerifyPersonal`、`JobKind.Extend`。

規則：
- 全部核准後進入 `Signing`，輪到的人在待辦匣看到「簽署」。
- 上傳檔必須以前一份的位元組開頭，新增恰好一個簽章，涵蓋整份檔案，憑證指紋是這個人登錄的，串到信任根，且沒有改動內容。不符時保留案件，說明哪一項不符，可以重傳。
- 沒有時間戳時接受，但記錄平台收到的時間並標示。
- 封存時對已簽章 PDF 加入驗證資料（憑證、CRL）與文件時間戳（B-LTA）。C# 依公司憑證鏈的 CRL 位址取得清單後交給引擎，引擎不連網；取不到時封存照常，標示「尚未補上長期驗證資料」並每日重試。

- [ ] 測試：`Signers_go_in_order_and_the_document_comes_into_force_after_the_last`、`Another_persons_certificate_is_refused`、`A_changed_file_is_refused_and_can_be_sent_again`、`An_unregistered_signer_cannot_be_named`、`An_archived_signature_verifies_after_the_certificate_expired`
- [ ] 失敗 → 實作 → 通過 → Commit

### Task 8: 設計稿

- [ ] 既有設計稿加入：管理／保存、保留、保留明細、資安案件、案件明細、分級政策、稽核（含鏈狀態）、銷毀證明；首頁「即將到期」與「交接」；文件頁的複審、保留、封存、銷毀、個人簽署；手機首頁。截圖自查後更新並告知使用者，不停下來等。

### Task 9: 介面

**Files:** Create `client/pages/Retention.tsx`、`client/pages/Security.tsx`、`client/Governance.tsx`；Modify `Home.tsx`、`Document.tsx`、`Admin.tsx`、`Approvals.tsx`、`Side.tsx`、`styles.css`；Test `tests/governance.cjs`

- [ ] 瀏覽器流程（先失敗）：1 文管建立保留後，管理者刪不掉文件；2 封存→申請銷毀→核准→看到證明；3 續用複審；4 停權→主管指定接手人→接手人看得到；5 大量下載→案件→第二人結案；6 分級政策兩人核准；7 個人簽署上傳錯檔被說明、正確檔完成
- [ ] 鍵盤、390 px 寬、`Promise` 錯誤訊息；對照設計稿看截圖 → Commit

### Task 10: 部署、停機與說明

- [ ] `deploy/compose.yaml`：`tracecase-audit` 儲存區（Object Lock）、新設定；`tests/failover.cjs` 加：銷毀途中停一台、稽核鏈在換手後連續且核對通過；CI 加入 `governance.cjs`；`docs/platform.md` 加「保存與銷毀」「資安中心」「稽核」「交接」。
- [ ] `scripts/test.sh`、四組瀏覽器流程、完整停機測試全部通過 → Commit → 獨立審查與一次修正
