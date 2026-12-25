![TraceCase Enterprise · 企業文件管理平台](docs/assets/tracecase.svg)

[![TraceCase CI](https://github.com/yuanchung-0439/TraceCase-Enterprise/actions/workflows/test.yml/badge.svg)](https://github.com/yuanchung-0439/TraceCase-Enterprise/actions/workflows/test.yml)

# TraceCase Enterprise ｜ 企業文件管理平台

各部門在自己的空間上傳、共用和一起編輯文件。檔案先經過檢測才開放，制度與公告經過簽核後蓋上公司數位簽章，到期依規定保存或銷毀，每個動作都留下可核對的紀錄。

> [!WARNING]
> 目前適合試用與驗收，**不可存放正式機密文件**。還缺哪些保護，見[目前的限制](docs/platform.md#目前的限制)。

## 啟動

需要 Docker Desktop，或 Docker Engine 加 Compose 2.24.4 以上。

```bash
deploy/up.sh
```

第一次使用要先建立管理員，並輸入 12 字以上的密碼：

```bash
deploy/up.sh run --rm migrate admin create admin
```

完成後開啟 <http://127.0.0.1:8096>。

## 功能

- **文件空間：** 部門、專案、全公司和個人空間，可以跨部門分享，並保留每個版本。
- **協作：** 多人線上編輯 Word、Excel 和 PowerPoint，也能簽出編輯、留言和交辦。
- **搜尋：** 搜尋檔名與內文，或直接提問，由平台摘錄原文並附上出處。
- **簽核與簽章：** 依文件類型和分級設定關卡，核准後蓋公司簽章，也能加上個人憑證簽署。
- **防護與稽核：** L1–L4 分級、檔案檢測、人工查核、異常通報，以及能發現竄改的稽核紀錄。L5 文件目前不收。
- **治理：** 到期複審、保存與凍結、雙人核准銷毀，以及離職交接。

## 程式位置

| 資料夾 | 內容 |
| --- | --- |
| `src/` | C#：身分、權限、簽核、簽章、稽核與 API |
| `engine/`、`guard/` | Python：檔案檢測、OCR、預覽、定稿與驗章。`guard/` 是可另外啟動的進階檢測服務，**目前沒有接上** |
| `client/` | React／TypeScript 操作介面 |
| `contracts/` | C# 與 Python 之間的工作格式，以及 API 契約 |
| `deploy/`、`ops/` | 部署、備份、復原與 Office 轉檔 |
| `tests/` | 自動測試、瀏覽器流程、停機與復原演練 |
| `tracecase/`、`web/` | [離線鑑識工具](docs/investigation.md)，和文件平台各自獨立 |

## 說明文件

- [平台說明](docs/platform.md)：操作、設定、服務組成與限制
- [正式上線](docs/go-live.md)：上線前的設定、檢查、備份與復原
- [效能測試](docs/performance/README.md)：容量、檢測速度、搜尋與多人編輯
- [決定與延後事項](docs/decisions.md)：實作時選擇的做法與代價
- [設計方案](docs/superpowers/specs/2026-12-24-enterprise-document-platform-redesign-design.md)

## 測試

需要 .NET SDK、Node.js 22、Python 3.11 和 Docker。安裝步驟見 [CI 設定](.github/workflows/test.yml)。

```bash
scripts/test.sh
```

瀏覽器流程與停機測試分別是 `tests/*.cjs` 和 `tests/failover.sh`，PR 更新和合併到 main 時會在 GitHub 上執行。
