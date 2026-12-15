# 企業模式端對端驗收

2026 年 12 月 15 日在 macOS 以空白資料庫重跑。**34 項功能檢查通過，1 筆正常文件誤擋**。從第一次 API 請求到五人登出共 23.97 秒，未計入服務啟動和清理。這是單輪業務流程的耗時，容量與延遲分布另見[壓測報告](README.md)。

[逐項結果與分類分數](secure-acceptance.json) · [啟動與清理](../../benchmarks/secure.py) · [驗收腳本](../../benchmarks/acceptance.py) · [企業部署](../production.md)

## 測試範圍

| 使用情境 | 實際檢查 |
| --- | --- |
| 員工登入與登出 | Dex 以 OIDC 和 PKCE 登入文件擁有者、接收者、主管、分析師與覆核人。重用回呼和已撤銷的工作階段回傳 401，缺少 CSRF 標頭的寫入回傳 403。 |
| 上傳前檢查 | ClamAV 1.5.5 使用離線病毒碼 28210 和額外的無害測試簽章。命中簽章或合成金鑰時回傳 422。依序中斷掃描與模型通道均回傳 503，文件數量不變。 |
| 文件分級與隔離 | 繁中圖像 PDF 經 OCR 列為 L4。Presidio 辨識臺灣地址。直接注入遭拒，含間接注入的文件進入隔離，獨立覆核解封後索引仍會重查來源。 |
| 問答與存取權 | BGE-M3 建立語意索引，Qwen 回答含發票引用且沒有信箱網域。獲准預覽者看見遮罩，無法利用該分享權限查詢擁有者索引。 |
| 核准與交付 | 主管核准後從 MinIO 交付原檔，逐位元組比對一致。重複兌換回傳 403，在圖譜查到申請、帳號、事件與告警，行為統計記錄成功和拒絕。 |
| 排程與複檢 | 兩個 Worker 透過 Redis 取件。Langflow 執行規章改版，第 2 版只有第 2 行變更。分析師不能自批政策，覆核人核准後複檢命中新機密詞，升到 L5 並拒絕預覽。 |

## 誤擋紀錄

含聯絡信箱的差旅文件可以上傳。排程將「財務部」改為「會計部」後，系統拒絕發布，文件仍維持第 1 版且未被隔離。以相同新內文試算，中文 mmBERT 為 0.8207，DeBERTa 為 0.9089。最高分達到 0.90，另一分數也超過 0.30，依[判斷規則](../../guard/fusion.py)直接判為高風險，沒有交給 Judge。另有獨立試算驗證 Judge 覆核路徑。

原檔保留列為通過的保護檢查，正常改版未能發布則單列品質警示。兩輪都出現此警示，未調整預設門檻。這組樣本不能估計企業誤報率，部署前需以各部門文件另做驗收。多樣本評測見[分類策略比較](security-release.md)。

## 在 Mac 重跑

1. 啟動本機 Docker 和 Ollama。依[企業部署第一節](../production.md)建立兩個 Python 環境，另外以 `.venv/bin/python -m pip install bcrypt` 安裝測試帳號雜湊套件。主機需有 file、Tesseract、華文黑體及可用的英文和繁中 OCR 語言檔。
2. 準備本機中文 mmBERT、DeBERTa 權重以及 Ollama 的 `qwen3:4b-instruct` 和 `bge-m3`。首次使用時執行下列命令。將設定中的模型和 tessdata 路徑改成本機位置，tessdata 目錄需含 `eng.traineddata` 和 `chi_tra.traineddata`。相對路徑從專案根目錄起算。

   ```sh
   mkdir -p data/acceptance
   cp -n examples/acceptance.json data/acceptance/local.json
   ```

3. 雙擊 [TraceCase-Verify.command](../../TraceCase-Verify.command) 或在專案根目錄執行 `./TraceCase-Verify.command`。首次拉取映像需要網路，Apple Silicon 須支援執行 linux/amd64 的 ClamAV 容器。
4. 檢視 `data/acceptance/results.json` 的 checks 與 issues。功能斷言失敗時程序傳回非零狀態，前一次結果移至 previous.json。品質警示不會造成非零狀態。啟動失敗可查看同目錄的 models.log、gateway.log 及 worker 日誌。

## 環境邊界

`TRACECASE_MODE=production` 僅在專用程序生效。閘道和 Dex 使用兩份臨時 TLS 憑證，信任範圍限於測試程序。所有發布埠只綁定 127.0.0.1，依序為閘道 18443、Dex 18556、PostgreSQL 18532、Redis 18679、MinIO 18900。ClamAV 容器停用網路，由私人 Unix socket 轉送到容器內的 clamdscan。測試建立合成帳號與資料，正常退出時關閉本輪容器和子程序，清除臨時金鑰。既有 Ollama 服務、模型、Docker 映像及本機設定會保留。

本次未接入公司 IdP 或正式憑證，未測病毒碼自動更新、真實惡意檔案檢出率、選配 Prompt Guard 2 或 Windows 整機部署。正式環境仍須執行[上線檢查](../production.md)與[還原演習](../recovery.md)。
