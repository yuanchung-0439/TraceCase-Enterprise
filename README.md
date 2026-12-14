# MalChronos ｜ 惡意程式家族分類紅隊驗收台

如果分類器對每一筆資料都指定一個已知家族，分析師應該直接採用哪些標籤，又要預留多少人力複核？本專案用跨時間測試和換版配對實驗，檢查自動分類可能帶來的錯誤。

預設實驗中，自動採用的 7,977 筆家族標籤有 95.66% 正確。然而，301 筆來自訓練期未見家族的樣本仍有 58 筆被誤收。依範例設定的 15% 上限，這次驗收結果為暫緩採用。

![BODMAS 逐月驗收與人工複核量試算](docs/dashboard.png)

## 本機展示

在儲存庫根目錄執行以下指令，開啟[驗收台](http://127.0.0.1:8080)。內附三次 BODMAS 實驗及 Malimg 配對統計。展示不需要模型權重、GPU 或外部服務。

```sh
python3 -m http.server 8080 --bind 127.0.0.1 --directory web
```

### 演練一　檢查未見家族誤收

1. 使用 Seed 42 的預設條件，點選 2020 年 7 月。79 筆未見家族樣本中有 22 筆被自動採用，誤收率 27.85%。
2. 將門檻從 90% 移至 99%。比較誤收數與送審量。手動調整的報告標示為探索模式。
3. 選取 Seed 43，查看驗證期找不到可行門檻的原因。修改人工複核率上限後按「執行驗收」，觀察結果。
4. 按「匯出報告」下載目前實驗的 Markdown，保留驗收條件、樣本分母和各月結果。

### 演練二　檢查換版造成的退步

在「模型換版回歸」選擇基準模型。Malimg 的兩個 ResNet-18 在同一批 1,197 張影像中有 24 張正誤不同。ImageNet 微調版修正 14 張，同時新增 10 張錯判。精確 McNemar 雙尾檢定 p = 0.5413，無法據此認定換版優勢穩定。

## 驗收結果

預設條件為自動分類正確率至少 95%、未見家族誤收率至多 15%、人工複核率至多 50%。這組數值是展示用的業務假設，可依團隊需求調整。三次訓練使用相同樣本，不可把筆數相加視為三批獨立資料。

| 實驗報告 | 驗證期選定門檻 | 測試期自動分類正確率 | 未見家族誤收 | 結論 |
| --- | ---: | ---: | ---: | --- |
| [Seed 42](docs/reports/seed-42.md) | 90% | 95.66% | 58 / 301 | 暫緩採用 |
| [Seed 43](docs/reports/seed-43.md) | 無解 | — | — | 未進入測試期驗收 |
| [Seed 44](docs/reports/seed-44.md) | 81% | 93.42% | 147 / 301 | 暫緩採用 |

## 命令列與 CI

Node.js 22 以上可直接使用。命令列和工作台共用驗收邏輯。

```sh
node scripts/verify.mjs web/evidence-42.json > report.md
node --test
python3 -m unittest discover -s tests
```

可在證據檔後加上政策 JSON 路徑，格式為 `{"accuracy":95,"unseen":15,"review":50}`。結束碼 0 代表符合條件，1 代表暫緩採用或無可行門檻，2 代表輸入錯誤。GitHub Actions 核對內附研究資料的預期結論，測試成功不表示模型通過驗收。

## 用研究資料重建證據

以下步驟使用本機 MalChronos 研究輸出。將 ROOT 指向包含 data、results、runs 的研究目錄。只載入可信任來源的權重和資料。可將輸出的 BODMAS JSON 透過「匯入證據」載入工作台。

```sh
python3.11 -m venv .venv
.venv/bin/python -m pip install -r requirements.txt
ROOT="/path/to/MalChronos"
.venv/bin/python scripts/build_evidence.py "$ROOT" --out web/evidence-42.json
.venv/bin/python scripts/build_evidence.py "$ROOT" --experiment runs/bodmas-43 --out web/evidence-43.json
.venv/bin/python scripts/build_evidence.py "$ROOT" --experiment runs/bodmas-44 --out web/evidence-44.json
.venv/bin/python scripts/compare_images.py "$ROOT" --out web/images.json
```

資料來源為 [BODMAS](https://whyisyoung.github.io/BODMAS/) 與 [Malimg](https://huggingface.co/datasets/yanjunxi/Malimg) 的既有研究實驗。儲存庫只保存彙整值，不含執行檔、原始樣本、樣本雜湊或模型權重。檔案是否有害、能否安全執行均不在驗收範圍內。

更多細節見[實驗設計與輸入契約](docs/architecture.md)。
