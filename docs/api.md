# 文件中心 API 開發手冊

[OpenAPI 3.1](openapi.json) · [來源與契約產生器](../enterprise/contract.py) · [獨立鑑識工作台 API](architecture.md#本機-api)

本機基址為 `http://127.0.0.1:8095/api`，桌面部署亦同。預設使用 JWT Cookie。所有帳密 POST（含登入）與 Cookie 寫入請求必須帶 `X-TraceCase: 1`。外部目錄模式支援 RS256 Bearer 或 OIDC 工作階段。下方以身分代碼作 Bearer 的範例限 `--demo`。時間欄位 `at` 為 UTC ISO 8601，`due`、`started`、`finished` 和 `expires` 使用 Unix 秒。

POST 需 Content-Length。上傳使用原始位元組，預設無單檔配額，按個人、公司與分級政策檢查。POST /flows 限 16 KiB，POST /studio/* 限 128 KiB，其他 POST 限 4096 bytes，採 UTF-8 JSON。無參數操作傳 `{}`。下載回應為二進位檔，OIDC 登入與回呼使用 303 重新導向，GET /studio/events 使用事件串流，其餘操作回傳 JSON。成功預設 200，建立編輯排程為 202。

## 身分與目錄

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| GET /config | 公開 | 回傳 setup、demo、production、directory、model、embedding、password、sso 與 session。session 表示是否有有效的本機 Cookie |
| POST /auth/setup | 空白桌面帳密庫 | username、password。僅首次啟用，建立 admin，隨後正常登入。已初始化回 409 |
| GET /admin/directory | 管理員 | departments、members、最近 60 筆 history。成員含 version，無密碼或摘要 |
| POST /admin/departments | 管理員 | code、label。更名另附目前名稱 previous。代碼衝突或版本過期回 409 |
| POST /admin/members | 管理員 | name、label、unit、role、password。部門須存在。角色為 employee、manager、analyst、reviewer 或 admin |
| POST /admin/members/{name} | 管理員 | 原帳號與完整成員資料，含 version、active。password 省略時沿用。禁止編輯自身，舊版本回 409 |
| GET /people | 已登入 | 同部門啟用帳號的 name、label、role，主管優先，不含自己 |
| POST /auth/login | 帳密模式 | username 為 1–64 個英數、底線或連字號，password 為密碼。成功回傳 user、expires，設定 tc_jwt Cookie。失敗回 401，限流回 429 |
| POST /auth/logout | 已登入 | 撤銷目前 jti、清除 Cookie，回傳 ok |
| POST /auth/password | 已登入 | current 為目前密碼，password 為 12–128 字新密碼。成功後所有既有 JWT 失效，須重新登入 |
| GET /sso/start | 已設定 OIDC | 設定五分鐘的 HttpOnly 嘗試 Cookie，303 轉往已指定的授權端點 |
| GET /sso/callback | 身分服務回呼 | 查詢參數 code、state 及同一次嘗試的 Cookie。驗證成功後設定 tc_session 並 303 轉回首頁 |
| POST /sso/logout | 瀏覽器 | 刪除本機工作階段，回傳 ok。無法登出企業身分服務 |
| GET /workspace | 全體 | user、role、documents、requests。`personal=true` 使各角色取得本人及當版獲授權文件，並回傳原角色、unit 與 personal。未指定時依職務授權。簽核人按單位篩選，分析師不取得用途，覆核人的兩份清單皆空 |
| POST /search | 已登入 | question 1–160 字。scope 預設 catalog，此模式下 use_model 預設 true。keyword、semantic 僅對應已索引的本人文件。回傳 filters、hits |
| POST /documents | 已登入 | name 必填，grade 可為 auto 或 L1 至 L5，預設 auto，升版須另附 doc 及 base。回傳 receipt、state、doc、version、level、digest、held |
| POST /documents/{doc}/{version}/index | 擁有者 | action 為 keyword、semantic 或 remove。回傳 parts、model。重建時會取代本版既有索引 |
| POST /documents/{doc}/{version}/tags | 擁有者 | labels 最多 100 字，空字串清除。標籤跟隨文件，對有權查閱者可見 |
| POST /documents/{doc}/{version}/grant | 擁有者 | recipient 為同部門帳號，enable 為布林值。另傳 `review=true` 可一併交辦。撤回使先前待簽及未使用核准失效 |
| POST /documents/{doc}/{version}/feedback | 當版受交辦者 | approve 為布林值。返回 state，值為 approved 或 returned。無授權回 403，無待辦或重複回覆回 409 |
| POST /documents/{doc}/{version}/preview | 擁有者或受授權員工 | 回傳 lines、watermark，受理時寫入預覽事件 |

`GET /workspace?personal=true` 的 documents 會列出當前版本的 reviews。每筆含 recipient、state、updated。擁有者看到發出的交辦，收件人只看到自己的回覆。以 `open` 表示待回覆。平台管理員一律取得個人文件範圍。

## 收件、簽核與協作

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| GET /drive | 已登入 | `personal=true` 僅回本人收件單與適用政策，另附調級候選人 approvers、分級規則 levels、公開檔名前綴 publicPrefix。預設依職務篩選。receipts 優先列全部待審單，其後依新到舊補至 100 筆。settings 是可見政策，people 為可管理對象 |
| POST /documents/{doc}/{version}/protection | 當版擁有者 | current、target、assignee。回傳 receipt、state、route。不可低於檢測下限，版本或待審狀態衝突回 409 |
| POST /drive/rules | 主管、資安 | scope、target、base 及完整規則。傳回新版本 id、actor、created 及規則內容 |
| POST /drive/receipts/{key} | 上傳者、當關審核人 | action、reason、fingerprint。回傳 state、doc、version |
| POST /drive/receipts/{key}/recheck | 擁有者 | 限 canRecheck 為真的舊格式收件單。提交 fingerprint，通過後產生新 receipt、doc 與 version。失敗保留原收件單 |
| GET /drive/receipts/{key}/report | 有權查看該收件單者 | Ed25519 簽章信封，payload.schema 為 tracecase-intake/1 |
| GET /documents/{doc}/{version}/reader?page=1&layout=true | 擁有者或獲授權員工 | 逐頁讀取。layout 預設為 false，回傳模式與欄位見[文件預覽](#文件預覽) |
| GET /documents/{doc}/{version}/comments | 同上 | 依時間倒序取最近 100 筆，包含 id、actor、body、created |
| POST /documents/{doc}/{version}/comments | 同上 | body 1 至 1,000 字，通過 DLP 後回傳更新清單 |

`POST /documents?name=guide.txt&grade=L5` 接收原始檔案。請對檔名做 URL 編碼。grade 是最低保密等級。released 才能使用文件編號與版本。pending 與 blocked 都回傳 held=true 且 doc、version 為 null。請以 receipt 查詢進度，避免重複送件。rejected 與 cancelled 為退回及撤回。長度無效或超過配額回 413，權限或格式政策不符回 403，檔案解析、防毒拒絕或內容不符回 422，檢測服務異常回 503。

### 文件預覽

`GET /api/documents/18/2/reader?page=1&layout=true` 優先取得版面或表格。省略 layout 時沿用文字閱讀或圖片預覽。每次回傳 `page`、`pages`、`mode`、`watermark` 和 `text`。`notice` 說明改用安全文字的原因。前端以回應的頁碼及模式更新工具列，切換模式後重設頁碼。

| mode | 內容 |
| --- | --- |
| page | `image` 為目前頁面的 WebP data URL，`text` 為空字串 |
| masked | 本頁不提供像素，`text` 僅含遮罩文字或受限提示。沿用原版面頁碼與 `layout=true` 繼續翻頁 |
| image | `image` 為重編碼圖片，`text` 為圖片說明 |
| table | `rows` 為已遮罩的二維字串陣列，`text` 為空字串 |
| text | `text` 為當頁安全文字，`image` 為 null。後續翻頁使用 `layout=false` |

```json
{"mode":"table","page":1,"pages":1,"rows":[["項目","進度"],["文件驗收","已完成"]],"text":"","image":null,"watermark":"FIN-17 · DOC-18 v2 · 2026-12-16T02:00:00+00:00"}
```

無權閱讀回 403，頁碼不存在回 404，策略、檢測結果或完整性異常回 409，無法產生安全內容回 422，必要檢測服務不可用回 503。成功讀取會留下 `reader.opened` 事件與頁碼。回應帶有 `Cache-Control: no-store`。轉檔 socket 只供平台內部使用，前端不取得原檔路徑、暫存 PDF 或下載權杖。

### 指派調級審核人

對 `POST /documents/18/2/protection` 提交下列資料，請求將第 2 版從 L3 調至 L2。assignee 取自 `GET /drive?personal=true` 的 approvers。收據上的 change 包含原等級、目標與指定帳號，chosen 為上傳時選擇的分級。簽核採用既有 `POST /drive/receipts/{key}`，每關重讀 fingerprint。若 state 為 released，讀取 `GET /workspace?personal=true` 的 scan.level 確認當前等級，原先的上傳收據保留原始結果。

```json
{"current":"L3","target":"L2","assignee":"MGR-02"}
```

### 個人上傳政策

主管設定同部門個人上限時提交下列 JSON。base 應取自最新設定的 id，初次設定為 0。容量留空傳 null，副檔名不限傳空陣列。更新會取代該範圍的完整設定。公司及其他角色所設的個人限制繼續有效。

```json
{"scope":"manager","target":"FIN-17","base":0,"max_mib":100,"extensions":["pdf","docx"]}
```

資安可設定 company（target 為空字串）、security（指定員工）及 level（L1 至 L5）。僅 level 可指定 admission、preview、share。admission 接受 auto、security、dual、deny。L5 只接受 dual 或 deny，preview 和 share 均須為 false。

```json
{"scope":"level","target":"L4","base":0,"max_mib":null,"extensions":[],"admission":"security","preview":true,"share":false}
```

`GET /drive` 取得 waiting、canReview、opaque、sha256、trail 與 64 位十六進位 fingerprint。每關須重新讀取 fingerprint。approve 使用 business 或 verified，未解析內容須確認外部檢查後使用 manual。reject 使用 risk，cancel 限本人並使用 withdrawn。收件狀態、指紋或策略變更回 409。政策變更後須由本人撤回再送。詳見[盲審及驗章](drive.md)。

## 編輯與下載

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| POST /documents/{doc}/{version}/edits | 擁有者 | find 為 1–100 字，replacement 最多 200 字。due 可省略，最遠 90 天。repeat 為 once、daily 或 weekly，runs 為總次數。回傳 id、due、state |
| GET /edits | 已登入 | 個人最近 100 筆，包含基底版本、預定與起訖時間、state 及 result。排隊及執行時另有 repeat 和 remaining。無替換參數 |
| POST /edits/{key}/cancel | 排程建立者 | queued 與 review 可取消，回傳 id |
| POST /requests | 擁有者或受授權員工 | doc、version、purpose 2–160 字、nonce 8–80 字。相同人、相同內容與 nonce 重送回傳原 id，內容不同回 409 |
| POST /requests/{key}/decision | 主管 | approve 必須為布林值，回傳 approved 或 denied。核准效期 900 秒 |
| POST /requests/{key}/transfer | 申請者 | 以當版核准兌換一次，回傳 application/octet-stream。禁止盲目重試，先查工作區傳輸狀態 |
| GET /requests/{key}/events | 分析師 | 當版發布、分享及遮罩預覽，加上指定申請的事件。ticket 為空的紀錄屬於版本層級 |
| POST /requests/{key}/review | 分析師 | outcome、task、citations 和 mode。模型通過檢查時另有 model 及 question |

### 內文查找與週期更新

以下使用合成資料，`DOC-1 v1` 需為登入員工所有。啟用 `--embedding bge-m3:latest` 後可使用 semantic。keyword 模式只建詞組索引。若嵌入不可用，回傳 503。索引為版本衍生資料，切換版本會失效，分享不繼承索引權限。

```sh
api=http://127.0.0.1:8095/api
employee='Authorization: Bearer FIN-17'
curl -fsS -H "$employee" --json '{"action":"semantic"}' "$api/documents/1/1/index"
curl -fsS -H "$employee" --json '{"scope":"semantic","question":"出差報銷"}' "$api/search"
curl -fsS -H "$employee" --json '{"action":"remove"}' "$api/documents/1/1/index"
curl -fsS -H "$employee" --json '{"find":"日期待填","replacement":"更新日 {{date}}","repeat":"weekly","runs":3}' "$api/documents/1/1/edits"
```

內文查找回傳至多 30 筆。每筆包含 id、name、version、part 及 score。part 從 1 起算，keyword 命中分數固定 1，semantic 依餘弦相似度排序。週期更新限定 2–52 次、替換文字包含 `{{date}}`，且原標記必須唯一。remaining 包含目前排程在內。每次成功會建立新任務 ID，透過 `GET /edits` 查看下一次執行與取消目標。單次任務的 runs 必須為 1。

## 文件整理與引用

| 方法與相對路徑 | 輸入 | 行為與回傳 |
| --- | --- | --- |
| POST /library | `ids` 1–50 個編號、`action`、選填 `folder` 最多 96 字 | 限擁有者。move、lock、unlock、trash、restore。回傳去重排序後的 ids 和 action。移回根目錄用空字串 |
| GET /trash | 無 | 回傳本人的回收清單，包含 id、name、version、folder、owner |
| GET /documents/{doc}/compare | `left` 與 `right` 為版本號 | 限擁有者。回傳兩個 versions、changed、差異行號 lines 和總行數差異 count。無法逐行比較時以 changed 為準 |
| POST /answers | `question` 1–200 字，`mode` 為 ask 或 summary，`ids` 最多六個文件編號 | 僅取本人已索引的當前版本。ask 省略 ids 時自動挑選，summary 須提供。回傳 mode 和 citations，每句附 doc、version、part、quote |

回答模式為 `ollama`、未配置模型時的 `extract`、模型錯誤時的 `fallback` 或無候選的 `insufficient`。回答前再查版本和索引。收到 409 時請重新取得工作區。`citations` 可以是空陣列，呼叫端應顯示證據不足。

## 編輯流程與代理

快速編輯使用 `/flows` 儲存個人範本，`/edits` 查詢及取消排程。轉至進階畫布時，用戶端將範本轉成節點及連線，先呼叫 `POST /studio/check`，驗證通過才載入草稿。轉換不會儲存進階版本、送件或複製週期。每個操作依真實登入者、文件擁有者及版本重新授權。

| 方法與相對路徑 | 身分 | 行為與回傳 |
| --- | --- | --- |
| POST /flows | 已登入 | name 1–60 字、level 為 L1 至 L5、match 與 otherwise 分別指定 review、run 或 deny。steps 為 1–8 個有序模組。相容舊式 find、replacement，不能與 steps 混用。回傳 id |
| GET /flows | 已登入 | 依編號倒序取得本人的範本，每筆含 id、spec。另存範本會產生新編號 |
| POST /flows/{key}/{doc}/{version}/preview | 擁有者 | 試算不入列。回傳 route、changes、size（位元組）。不回傳原文。deny 回 403 |
| POST /flows/{key}/{doc}/{version} | 擁有者 | 送出 `{}` 或指定 due，最遠 90 天。repeat 預設 once，runs 預設 1。daily、weekly 限單步文字替換，指定 2–52 次並在替換內容加上 `{{date}}`。每版重新比對分流。當版分級達門檻走 match，否則走 otherwise。deny 回 403，其餘回 200 與 id、due、state。相同版本已有待辦回 409 |
| GET /inbox | 已登入 | 回傳 reviews、delegations。主管或有效代理人可見同單位、非本人申請的待覆核模組和參數 |
| POST /inbox/{key} | 主管或代理人 | key 是任務編號。`approve` 僅限布林值。通過回 queued，退回為 cancelled，重複決定回 409 |
| POST /delegations | 主管 | `agent` 為同單位員工，`hours` 為 1–168 小時，0 撤銷。回傳 agent、expires。只適用編輯覆核，下載核准權限不變 |
| GET /behavior | 分析師 | 回傳依風險遞減的 actor、downloads、denied、baseline、score、evidence。事件編號供核對 |
| GET /health | 分析師 | 讀取 ok、queue 與各狀態 jobs 筆數。故障時仍可能回 200，請檢查 ok |

每個模組以 op 指定操作。`replace` 需要 find（1–100 字）及可留空的 value。`append` 需要非空 value。value 上限 200 字。`trim`、`uppercase`、`lowercase` 不需文字參數。所有步驟作用於整份 UTF-8 TXT 或 CSV，包含標題列，任一步產生空白內容或超過 256 KiB 即失敗。替換找不到目標、整體無變更都不發布。試算不會呼叫 lfx 或檢測最終輸出，實際工作仍會重新核對權限及防護策略。

Prometheus 使用獨立的 `GET /metrics`，路徑不含 `/api`。需提供 `Authorization: Bearer <TRACECASE_METRICS_TOKEN>`。未配置或不符回 403，成功為文字格式的計數、延遲分布與任務數，未列入應用 API 契約。

以下在演練庫建立測試文件，核對引文後交主管簽核。需安裝 jq 並啟用 lfx。

```sh
api=http://127.0.0.1:8095/api
employee='Authorization: Bearer FIN-17'
doc=$(curl -fsS -H "$employee" --data-binary '差旅交通費核銷需附發票。主管審核後交財務部。' "$api/documents?name=travel.txt" | jq -er .doc)
curl -fsS -H "$employee" --json '{"action":"keyword"}' "$api/documents/$doc/1/index"
curl -fsS -H "$employee" --json "{\"question\":\"差旅核銷要附什麼？\",\"ids\":[$doc]}" "$api/answers"
flow=$(curl -fsS -H "$employee" --json '{"name":"差旅規範","level":"L2","match":"review","otherwise":"deny","steps":[{"op":"trim"},{"op":"replace","find":"財務部","value":"會計部"}]}' "$api/flows" | jq -er .id)
curl -fsS -H "$employee" --json '{}' "$api/flows/$flow/$doc/1/preview"
job=$(curl -fsS -H "$employee" --json '{}' "$api/flows/$flow/$doc/1" | jq -er .id)
curl -fsS -H 'Authorization: Bearer MGR-02' --json '{"approve":true}' "$api/inbox/$job"
curl -fsS -H "$employee" "$api/edits"
```

## 資安防護與隔離

[技術設計與狀態轉換](security.md) · [對應程式](../enterprise/security.py)

通過 HTTP 入口檢查後，閘道為每次請求產生 `X-Request-ID`。保留此回應標頭，交由分析師按完整編號查詢。一般 HTTP 紀錄和防護步驟的涵蓋範圍不同。若請求未執行防護檢查且沒有觸發拒絕，防護判定可能為空。

| 方法與相對路徑 | 身分 | 輸入與結果 |
| --- | --- | --- |
| GET /security | 分析師、覆核人 | 選填 `action` 為 allow、sanitize、flag、block，另可給 `request_id` 精確比對。回傳 policy、rpm、parallel、pending、resolved、decisions。篩選只套用於 decisions |
| POST /security/holds | 分析師 | `doc`、`version` 為正整數。`reason` 為 distribution、integrity 或 content。成功回傳 `{"id":1,"state":"held"}` |
| POST /security/holds/{key}/release | 覆核人 | `key` 為隔離單號。`resolution` 為 verified 或 false_positive。成功回傳 `{"id":1,"state":"released"}` |

`pending` 包含所有未解封單、文件持有人、大小、摘要和分類。`resolved` 回傳最近 30 筆解封紀錄。`decisions` 按編號倒序列出最多 100 筆，覆核人取得空陣列。判定記錄包括 request_id、actor、at、route、policy、status、action 和按順序排列的 steps。每一步含 stage、action、rule，有關聯版本時另有 doc 和 version。

| 狀態 | 呼叫端處理 |
| --- | --- |
| 200 且 `held=true` | 文件已保存並隔離。顯示版本與隔離狀態，不開放後續資料操作 |
| 403 | 查詢或編輯內容受限、角色不符、已隔離或無法自行解封。保存請求編號 |
| 404 | 找不到該隔離單或文件 |
| 409 | 版本改變、重複解封或原檔無法驗證。重新取得隔離單並核對來源 |
| 422 | 欄位格式不符、無法解析或疑似憑證。失敗的上傳不建立版本 |
| 429 | 最近 60 秒的模型請求或同時處理數超額。停止立即重送，稍後再試 |

以下使用演練身分建立全新的合成文件，隔離後以另一個角色覆核。需有 jq。實際案件須先核對原檔來源與業務依據。

```sh
api=http://127.0.0.1:8095/api
soc='Authorization: Bearer SOC-04'
audit='Authorization: Bearer AUD-01'
doc=$(curl -fsS -H 'Authorization: Bearer FIN-17' --data-binary 'sample policy' "$api/documents?name=hold-test.txt" | jq -er .doc)
hold=$(curl -fsS -H "$soc" --json "{\"doc\":$doc,\"version\":1,\"reason\":\"distribution\"}" "$api/security/holds" | jq -er .id)
curl -fsS -H "$soc" "$api/security?action=flag" | jq '.decisions[0]'
curl -fsS -H "$audit" "$api/security" | jq --argjson k "$hold" '.pending[] | select(.id == $k)'
curl -fsS -H "$audit" --json '{"resolution":"verified"}' "$api/security/holds/$hold/release"
```

## 調查與稽核

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| GET /audit | 分析師 | denied=true 限 400 以上。回傳最近 100 筆已匹配 API 的身分、路由、數字參數、回應碼與開始回應前的毫秒數 |
| GET /alerts | 分析師、覆核人 | id 為觸發事件編號，亦為案件編號。覆核人僅見已送審及結案 |
| GET /cases/{number} | 分析師、覆核人 | 驗章後回傳事件快照、版本摘要和 history |
| POST /cases/{number} | 依動作區分 | 分析師 open 或 submit，覆核人 return 或 close。revision 等於 history 長度，立案為 0。除立案之外，note 須為 2–800 字。submit 可附 query，至少命中一筆 |
| POST /cases/{number}/plan | 分析師 | question 1–240 字。回傳 group 和 mode，不會自動查詢或送審 |
| POST /cases/{number}/query | 分析師、覆核人 | group 為 all、approval、delivery、refused、complete 之一。actor 可略。matched 為類別結果，citations 為再依帳號篩選後的事件 |
| GET /cases/{number}/report | 分析師、覆核人 | 僅 closed。回傳 payload 和 Base64 signature。驗章時使用服務公開金鑰 |

## 可重現範例

僅限演練模式。需要 curl 與 jq，於儲存庫根目錄執行。以下命令建立合成資料、找檔、兌換核准，再安排文件編輯。

```sh
api=http://127.0.0.1:8095/api
employee='Authorization: Bearer FIN-17'
doc=$(printf 'department,salary\nDemo,80000\n' | curl -fsS -H "$employee" \
  -H 'Content-Type: application/octet-stream' --data-binary @- \
  "$api/documents?name=Payroll.csv" | jq -r .doc)
curl -fsS -H "$employee" --json '{"question":"找出薪資 CSV 文件"}' "$api/search"
request=$(curl -fsS -H "$employee" --json \
  "{\"doc\":$doc,\"version\":1,\"purpose\":\"月結對帳\",\"nonce\":\"monthly-$doc\"}" \
  "$api/requests" | jq -r .id)
curl -fsS -H 'Authorization: Bearer MGR-02' --json '{"approve":true}' "$api/requests/$request/decision"
curl -fsS -H "$employee" --json '{}' "$api/requests/$request/transfer" -o "data/payroll-$doc.csv"
curl -fsS -H "$employee" --json '{"find":"Demo","replacement":"Finance"}' "$api/documents/$doc/1/edits"
curl -fsS -H "$employee" "$api/edits"
```

## 失敗處理與維護

錯誤通常回傳 `{"detail":"原因"}`，輸入驗證失敗不回顯提交值。400 為檔名或大小無效，401 需重新認證，403 表示拒絕執行，404 表示目標不存在，409 應重新取得版本或案件狀態，413 為請求長度錯誤，422 表示格式或內容檢測失敗，429 表示模型限額已滿，503 表示儲存服務不可用。未通過 Host 或 Origin 檢查時可能只有 403 狀態碼。排程入列後的失敗須查 `GET /edits`，202 僅表示入列成功。

執行 `python -m enterprise.contract` 從路由與欄位模型更新 OpenAPI。契約測試檢查全部操作與已提交檔案是否一致。巢狀回應以通用物件及陣列表達，狀態轉換與欄位語義以本頁和整合測試為準。

## 防護策略與證據圖譜

所有路徑以下列 `/api` 為前綴。每個 POST 使用 JSON，欄位容量仍受入口 4,096 bytes 限制。下列角色由閘道判定。

| 方法與路徑 | 權限 | 契約 |
| --- | --- | --- |
| GET /security/policies | 分析師、覆核人 | revision、spec、最近 50 筆 history、尚在核准效期的 exceptions 和 services。clamd 表示配置狀態 |
| POST /security/trial | 分析師、覆核人 | sample 為 1–500 字，spec 為待試算規則。回傳 action、fields、classifier，不回傳原文。只試算文字，不解析檔案 |
| POST /security/policies | 分析師 | base 必須等於生效版號，spec 是完整策略。回傳 id、pending。僅允許一筆待覆核提案 |
| POST /security/policies/{key}/decision | 覆核人 | 送出 `{"approve":true}` 或 false，作者不能自行決定。核准會撤銷既有待審、未用下載核准並清空內文索引 |
| POST /security/exceptions/{key}/decision | 覆核人 | key 是主管已核准的下載申請編號。只限受限單位、未過期、相同版本和政策，原核准人、持有人及申請人不可自批 |
| POST /security/rescan/{doc}/{version} | 分析師 | 空物件，僅目前未隔離版本。核對原檔摘要後複檢，清除此文件索引，回傳 level、held、revision |
| GET /security/graph/{doc}/{version} | 分析師 | root、digest、nodes、edges、truncated。依事件編號倒序取 200 筆，邊含 source、target 與 relation |
| GET /behavior | 分析師 | 交付、拒絕、位元組、非上班、相異文件、跨單位拒絕、分數與最近十筆事件。signals.mode 為 baseline、inactive 或 ml |

一次完整的策略提案如下。未提供的欄位採預設值。回復既有政策時，請先讀取現行 revision，把先前核准版本的 spec 放入新的提案。

```json
{
  "base": 0,
  "spec": {
    "terms": ["晨星計畫"],
    "threshold": 0.9,
    "hold": "L5",
    "burst": 3,
    "public_prefix": "公開-",
    "restricted_units": ["finance"]
  }
}
```

機密詞最多 30 個，每個 2–40 字。受限單位最多 20 個，使用目錄代碼。分類門檻為 0.50–0.99，隔離門檻可設 L3、L4、L5。十分鐘交付告警門檻為 2–50 次。公開前綴至多 25 字，預設停用。L1 標籤仍需同單位授權與主管簽核。

回應 409 時重新讀取版本、隔離或覆核狀態。422 代表提交內容、格式或檢測未通過。依賴服務異常回 503，請保存 X-Request-ID。已登記的防護服務失敗時，不會改走未檢測發布。

## 流程設計中心

[資料模型、節點與控制流程](workflow-studio.md) · [可匯入的圖形定義](../examples/expense-workflow.json)

下表路徑相對於 `/api/studio`。流程編號與工作編號各自獨立。`version` 指文件版本，`flow` 指保存的流程 ID。以 JWT Cookie 呼叫時仍須遵守同源及寫入標記要求。

| 方法及路徑 | 使用者 | 參數及結果 |
| --- | --- | --- |
| GET /catalog | 已登入 | registry 以代碼索引 label、category、family、fields。versions 含 spec、parent、digest、owner、unit、state、canReview，bindings 為本人已綁定的流程 ID |
| POST /plan | 已登入 | `{"question":"遮罩後主管核准"}`。回傳 mode 為 ollama 或 rules，graph 是未保存草稿 |
| POST /check | 已登入 | 直接傳 Graph，取回 waves 與 digest。檢查結構與參數，不讀文件 |
| POST /versions | 已登入 | `{"graph":Graph,"parent":null,"share":false}`。parent 可填有權使用的來源版本 ID。share 為 true 時新增待審版本。回傳 id、digest |
| POST /versions/{id}/decision | 主管或稽核 | `{"approve":true}` 核准他人的待審版，false 退回。回傳 shared 或 rejected 狀態 |
| POST /versions/{id}/binding | 已登入 | `{"approve":true}` 啟用指定來源事件，false 解除。回傳 enabled。手動觸發器不可綁定 |
| POST /versions/{id}/preview | 文件擁有者 | `{"doc":7,"version":2}`。回傳 timeline、terminal、size 和遮罩 excerpt。需要覆核的步驟標為 requires_review |
| POST /versions/{id}/start | 文件擁有者 | `{"targets":[{"doc":7,"version":2}],"due":null}`。due 可傳 Unix 秒。回傳 jobs 陣列及 due |
| GET /runs | 已登入 | 回傳本人最近 100 筆或符合本人審核資格的待辦。欄位含 job、flow、state、doc、version、revision、source、timeline、waiting、votes、canReview、delivery。待審者另取得 spec |
| POST /runs/{job}/action | 建立者或關卡審核人 | action 可為 pause、resume、cancel、approve、reject。最後兩者須附 waiting 中的 node 及 fingerprint。回傳新 state |
| GET /runs/{job}/report | 建立者、資安或稽核 | 限 completed、failed 或 cancelled。回傳 `payload` 及 Base64 編碼的 `signature`，格式為 `tracecase-workflow/1` |
| GET /events | 已登入 | `text/event-stream`。每 1.5 秒重驗身分，內容變更才推送版本雜湊。約 30 秒後需重連。前端再取 /runs，同步失敗時改用輪詢 |

### 以演練帳號驗證合計門檻

下列命令在專案根目錄執行，需安裝 jq 並啟動獨立的 `--demo` 服務。建立的文件、工作及事件都會留在該演練資料庫。

```sh
base=http://127.0.0.1:8095/api
employee='Authorization: Bearer FIN-17'
manager='Authorization: Bearer MGR-02'
analyst='Authorization: Bearer SOC-04'
doc=$(printf 'item,amount\nhotel,9800\ntaxi,500\n' | curl -fsS -H "$employee" --data-binary @- "$base/documents?name=expenses.csv" | jq -er .doc)
curl -fsS -H "$employee" --json @examples/expense-workflow.json "$base/studio/check"
flow=$(jq '{graph:.,share:false}' examples/expense-workflow.json | curl -fsS -H "$employee" --json @- "$base/studio/versions" | jq -er .id)
target=$(jq -nc --argjson doc "$doc" '{doc:$doc,version:1}')
curl -fsS -H "$employee" --json "$target" "$base/studio/versions/$flow/preview"
job=$(jq -nc --argjson t "$target" '{targets:[$t]}' | curl -fsS -H "$employee" --json @- "$base/studio/versions/$flow/start" | jq -er '.jobs[0]')
curl -fsS -H "$manager" "$base/studio/runs" | jq --argjson j "$job" '.[] | select(.job==$j)'
```

等目標工作進入 `review`，檢視當前路徑後，由相應帳號逐次簽核。下列操作以主管為例，第二次請等 Worker 重算並確認資安待辦後，把 `who` 改成 `"$analyst"`。每次都從該身分的最新待辦取得關卡指紋。

```sh
who="$manager"
vote=$(curl -fsS -H "$who" "$base/studio/runs" | jq -ce --argjson j "$job" '.[] | select(.job==$j and .canReview) | .waiting | {action:"approve",node,fingerprint}')
test -n "$vote" && curl -fsS -H "$who" --json "$vote" "$base/studio/runs/$job/action"
```

確認終態後下載。非演練環境可使用部署主機保管的簽章公鑰驗證報告。演練站若未指定持久金鑰，重啟後金鑰會改變。

```sh
curl -fsS -H "$employee" "$base/studio/runs/$job/report" -o "workflow-$job.json"
```

拒絕存取回 403，找不到版本回 404，文件過期、重複工作或失效指紋回 409，請求過大回 413，無效圖形或欄位回 422，模型預算不足回 429，必要服務無法使用可回 503。已入列工作的錯誤請從 `state`、`result` 或 `timeline` 取得。不可自行把上一次核准內容套到另一項工作。
