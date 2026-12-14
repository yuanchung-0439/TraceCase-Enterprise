# 文件中心 API 開發手冊

[OpenAPI 3.1](openapi.json) · [來源與契約產生器](../enterprise/contract.py) · [獨立鑑識工作台 API](architecture.md#本機-api)

本機基址為 `http://127.0.0.1:8093/api`，Compose 使用 8095。除 `GET /config` 與登入流程外，使用 `Authorization: Bearer <token>` 或 OIDC 工作階段 Cookie。Cookie 模式下 POST 必須帶 `X-TraceCase: 1`。演練模式以角色代碼作 token。金鑰或企業權杖模式請改用實際憑證。時間欄位 `at` 為 UTC ISO 8601，`due`、`started`、`finished` 和 `expires` 使用 Unix 秒。

POST 需 Content-Length。上傳使用原始位元組，最多 5 MiB。其他 POST 限 4096 bytes，採 UTF-8 JSON。無參數操作傳 `{}`。下載回應為二進位檔，登入與回呼使用 303 重新導向，其他操作回傳 JSON。成功預設 200，建立編輯排程為 202。

## 身分與目錄

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| GET /config | 公開 | 回傳 demo、directory、model、embedding、sso 與 session。session 表示是否有有效的本機 Cookie |
| GET /sso/start | 已設定 OIDC | 設定五分鐘的 HttpOnly 嘗試 Cookie，303 轉往已指定的授權端點 |
| GET /sso/callback | 身分服務回呼 | 查詢參數 code、state 及同一次嘗試的 Cookie。驗證成功後設定 tc_session 並 303 轉回首頁 |
| POST /sso/logout | 瀏覽器 | 刪除本機工作階段，回傳 ok。無法登出企業身分服務 |
| GET /workspace | 全體 | user、role、documents、requests。員工可見自己及當版獲授權文件。簽核人按單位篩選，分析師不取得用途，覆核人的兩份清單皆空 |
| POST /search | 員工 | question 1–160 字。scope 預設 catalog，此模式下 use_model 預設 true。keyword、semantic 僅對應已索引的本人文件。回傳 filters、hits |
| POST /documents | 員工 | 查詢字串 name 必填，升版須另附 doc 及 base。回傳 doc、version、digest |
| POST /documents/{doc}/{version}/index | 擁有者 | action 為 keyword、semantic 或 remove。回傳 parts、model。重建時會取代本版既有索引 |
| POST /documents/{doc}/{version}/tags | 擁有者 | labels 最多 100 字，空字串清除。標籤跟隨文件，對有權查閱者可見 |
| POST /documents/{doc}/{version}/grant | 擁有者 | recipient 為同單位員工代碼，enable 為布林值。撤回使先前待簽及未使用核准失效 |
| POST /documents/{doc}/{version}/preview | 擁有者或受授權員工 | 回傳 lines、watermark，受理時寫入預覽事件 |

## 編輯與下載

| 方法與相對路徑 | 權限 | 輸入及輸出 |
| --- | --- | --- |
| POST /documents/{doc}/{version}/edits | 擁有者 | find 為 1–100 字，replacement 最多 200 字。due 可省略，最遠 90 天。repeat 為 once、daily 或 weekly，runs 為總次數。回傳 id、due |
| GET /edits | 員工 | 個人最近 100 筆，包含基底版本、預定與起訖時間、state 及 result。排隊及執行時另有 repeat 和 remaining。無替換參數 |
| POST /edits/{key}/cancel | 排程建立者 | 僅 queued 可取消，回傳 id |
| POST /requests | 擁有者或受授權員工 | doc、version、purpose 2–160 字、nonce 8–80 字。相同人、相同內容與 nonce 重送回傳原 id，內容不同回 409 |
| POST /requests/{key}/decision | 主管 | approve 必須為布林值，回傳 approved 或 denied。核准效期 900 秒 |
| POST /requests/{key}/transfer | 申請者 | 以當版核准兌換一次，回傳 application/octet-stream。禁止盲目重試，先查工作區傳輸狀態 |
| GET /requests/{key}/events | 分析師 | 當版發布、分享及遮罩預覽，加上指定申請的事件。ticket 為空的紀錄屬於版本層級 |
| POST /requests/{key}/review | 分析師 | outcome、task、citations 和 mode。模型通過檢查時另有 model 及 question |

### 內文查找與週期更新

以下使用合成資料，`DOC-1 v1` 需為登入員工所有。啟用 `--embedding bge-m3:latest` 後可使用 semantic。keyword 模式只建詞組索引。若嵌入不可用，回傳 503。索引為版本衍生資料，切換版本會失效，分享不繼承索引權限。

```sh
api=http://127.0.0.1:8093/api
employee='Authorization: Bearer FIN-17'
curl -fsS -H "$employee" --json '{"action":"semantic"}' "$api/documents/1/1/index"
curl -fsS -H "$employee" --json '{"scope":"semantic","question":"出差報銷"}' "$api/search"
curl -fsS -H "$employee" --json '{"action":"remove"}' "$api/documents/1/1/index"
curl -fsS -H "$employee" --json '{"find":"日期待填","replacement":"更新日 {{date}}","repeat":"weekly","runs":3}' "$api/documents/1/1/edits"
```

內文查找回傳至多 30 筆。每筆包含 id、name、version、part 及 score。part 從 1 起算，keyword 命中分數固定 1，semantic 依餘弦相似度排序。週期更新限定 2–52 次、替換文字包含 `{{date}}`，且原標記必須唯一。remaining 包含目前排程在內。每次成功會建立新任務 ID，透過 `GET /edits` 查看下一次執行與取消目標。單次任務的 runs 必須為 1。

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
api=http://127.0.0.1:8093/api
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

錯誤通常回傳 `{"detail":"原因"}` 或 FastAPI 欄位錯誤陣列。400 為檔名或大小無效，401 需重新認證，403 表示拒絕執行，404 表示目標不存在，409 應重新取得版本或案件狀態，413 為請求長度錯誤，422 表示格式或內容檢測失敗，503 表示儲存服務不可用。未通過 Host 或 Origin 檢查時可能只有 403 狀態碼。排程入列後的失敗須查 `GET /edits`，202 僅表示入列成功。

執行 `python -m enterprise.contract` 從路由與欄位模型更新 OpenAPI。契約測試檢查 26 個操作與已提交檔案是否一致。巢狀回應以通用物件及陣列表達，狀態轉換與欄位語義以本頁和整合測試為準。
