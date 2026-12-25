# 重建薪資表異動

這是獨立的本機工具，和文件平台沒有共用帳號或資料。需要 Python 3.11 以上：

```bash
python -m pip install -r requirements.txt && python -m tracecase
```

開啟 <http://127.0.0.1:8090>。第一次啟動會建立一個示範案件。

1. 在「事件時間軸」開啟第 7 筆事件。檢查 [files.csv](../examples/files.csv) 第 5 行，確認 FIN-07 上的 SheetDesk.exe 於 01:16:02 UTC 記錄修改。
2. 進入「調查流程畫布」，點選「交集」。6 筆含 Payroll 的路徑紀錄與 3 筆修改事件只重合 1 筆。
3. 點選「同機同帳號時間窗」再開啟「關聯圖」。9 筆相關紀錄包含登入、程序啟動、檔案存取與同步。點選 Payroll.xlsx 可定位其中 3 筆直接提及該物件的事件。
4. 點選事件回到時間軸，記下觀察結果。另一台主機 FIN-03 有存取紀錄，現有證據無法據此認定該主機也曾修改檔案。
5. 匯出 HTML，離線開啟或列印成 PDF。時間軸頁沿用目前篩選條件，圖譜頁沿用圖譜範圍，其餘頁面匯出全案事件。每份報告都會包含全案來源與筆記，分享前應檢查內容。

![關聯圖中的主機、帳號、程序與檔案](graph.png)

## 建立自己的流程

點選來源節點，選擇操作後按「加入節點」。也可從既有節點按「從此節點連線」再點目標，或在右側調整輸入。拖曳節點可安排位置，拖曳空白處平移，左下角提供縮放與適合視窗。

| 節點 | 用途 |
| --- | --- |
| 全部事件 | 讀取本案正規化事件 |
| 主機、帳號、程序、路徑、來源名稱 | 忽略大小寫的文字包含查詢 |
| 事件類型 | 精確比對登入、程序啟動、存取、修改等類型 |
| 交集、聯集 | 組合至少兩個分支，以事件 ID 去重 |
| 同機同帳號時間窗 | 以輸入事件為中心，從全案取回同主機與帳號在前後指定秒數內的紀錄 |

按「執行流程」保存節點配置、來源摘要及每個節點輸出的事件編號。匯出流程 JSON 可帶到其他案件使用，檔案保留查詢條件與座標，不含事件內容。未執行的修改不會自動保存。

![時間軸、來源位置與事件筆記](timeline.png)

## 資料與限制

- 範例來源為 [Windows XML](../examples/security.xml)、[CSV](../examples/files.csv) 和 [JSONL](../examples/sync.jsonl)，全部為合成資料。支援 Windows 安全性稽核事件 4624、4688、4663。原生 EVTX 需先匯出成 XML。
- 每個來源最多 5 MiB、5,000 筆有效事件，每案最多 10,000 筆，每個流程最多 20 個節點。圖譜依事件數各取前 10 個實體，完整資料保留於時間軸。
- 原始檔、事件、筆記與執行紀錄存放於 data/tracecase.sqlite3。服務限本機使用，無多人權限管理或資料庫加密。只在受控電腦處理已獲授權的資料。
- 雜湊核對僅檢查匯入後保存的原始內容。實體共現與時間接近是調查線索，不能證明因果、檔案實際內容差異或操作者身分。

## 架構

```mermaid
flowchart LR
  A[XML / CSV / JSONL] --> I[事件解析與 UTC 正規化]
  I --> S[(SQLite)]
  S --> T[事件時間軸]
  S --> D[拓撲排序與集合運算]
  D --> R[節點輸出快照]
  R --> T
  R --> G[SVG 關聯圖]
  G --> T
  T --> N[事件註記]
  N --> S
  S --> H[HTML 調查報告]
```

[本機服務](../tracecase/__main__.py) 使用 ThreadingHTTPServer，每個請求取得獨立的 SQLite 連線。寫入以 BEGIN IMMEDIATE 開啟交易。[資料層](../tracecase/store.py) 將來源原始位元組、雜湊及正規化事件一起提交。原始內容重複或任何有效格式的事件無法解析時，整個來源不寫入。相同檔案可以獨立匯入不同案件。

### 事件欄位

CSV 使用 UTF-8 標題列，JSONL 每行一個物件。所有欄位皆為文字，每欄上限 512 字元。CSV 來源位置為該筆資料結束行號，JSONL 為行號，XML 為事件在檔案中的順序，另存 EventRecordID。

| 欄位 | 必填條件 | 內容 |
| --- | --- | --- |
| at | 必填 | ISO 8601，必須含時區，統一為 UTC，精度至微秒 |
| host | 必填 | 主機名稱 |
| kind | 必填 | login、process、access、create、modify、rename、delete、restore |
| user | 選填 | 建議採用網域與帳號的完整組合，避免同名碰撞 |
| process、pid、parent | 選填 | 程序名稱或路徑、程序編號、父程序名稱 |
| path | 除 login、process 外必填 | 物件名稱或檔案路徑 |
| bytes、reason | 選填 | 文件閘道事件的位元組數與原因代碼，字串格式 |
| code、record | 選填 | 事件類別代碼與來源紀錄編號 |

XML 限 Microsoft-Windows-Security-Auditing 提供者的 Event 或 Events 文件。使用 defusedxml 拒絕 DTD。其他提供者與事件代碼計入略過數。若全部略過則拒收該檔。

| 事件 | 正規化方式 |
| --- | --- |
| [4624](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4624) | login，取 TargetDomainName 與 TargetUserName |
| [4688](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4688) | process，取建立者 SubjectUserName、NewProcessName、NewProcessId 與 ParentProcessName |
| [4663](https://learn.microsoft.com/en-us/windows/security/threat-protection/auditing/event-4663) | access，取主體、ProcessName、ProcessId 與 ObjectName。未從存取權限推斷內容遭修改 |

### 畫布與歷史

[流程引擎](../tracecase/flow.py) 接受固定操作集合，不執行使用者提供的程式。每個節點有 id、op、value、parents、x、y。來源沒有輸入，聯集與交集至少兩個輸入，其他節點只接受一個。執行前驗證輸入數量、參照與座標，再以 TopologicalSorter 檢查循環並決定順序。

時間窗先將中心事件按主機及帳號分組，排序時間戳後以二分搜尋檢查每筆候選事件。前後邊界皆包含，空帳號只保留原事件，避免無帳號紀錄被串接。對 N 筆事件，單一時間窗的時間上界為 O(N log N)。保存的結果以事件 ID 參照資料庫，後續匯入不會改寫歷史。重新執行採用當前全部來源。

[關聯圖](../web/canvas.mjs) 依一筆事件中的主機、帳號、程序、物件順序連接有值的相鄰欄位。程序按主機及名稱群組，不代表唯一的作業系統程序實例。帳號與路徑按原字串分組，同名路徑可能屬於不同磁碟。每條線保留共同事件 ID，線寬反映事件數。多跳路徑可能結合不同事件，調查時應回查對應來源。

### 本機 API

| 方法 | 路徑 | 行為 |
| --- | --- | --- |
| GET / POST | /api/cases | 列出案件，或以 title 新增 |
| GET | /api/case?case=1 | 取得案件、事件、筆記、來源與執行清單 |
| POST | /api/import?case=1&name=files.csv | 原始檔位元組 |
| GET | /api/verify?case=1 | 對已存原始內容重新計算 SHA-256 |
| POST | /api/note?case=1 | 以 eid 與 note 附加筆記 |
| POST | /api/run?case=1 | 執行 graph 節點陣列 |
| GET | /api/run?case=1&id=1 | 讀取指定案例的歷史流程與結果 |

POST 需要 X-TraceCase 標頭值 1。服務綁定 127.0.0.1，限制 Host 與瀏覽器來源。具有本機存取能力的程式仍可操作 API 或修改 SQLite。資料庫與雜湊同處一個信任邊界，無外部時間戳、數位簽章或獨立保管紀錄。正式鑑識仍需另外保存原始媒體與取得過程。

### 測試範圍

Python 測試涵蓋跨案隔離、重複來源、原始內容變更、無效事件、時區、圖形循環、集合與時間窗。Node.js 測試涵蓋節點分組、來源事件參照、標籤轉義和顯示上限。Playwright 以隔離案件庫操作調查流程，包含變更搜尋路徑、連線、輸出檔、筆記、雜湊檢查及窄螢幕版面。
