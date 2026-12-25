import { useState } from "react";
import { Check, ShieldCheck } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { Dialog, Field, FileMark, Icon, LevelMark, Loading, Problem, reasonText, size, text, useAction, when } from "../ui";

type Item = S<"ReviewItem">;
const ANTIVIRUS: Record<string, string> = { clean: "未發現惡意程式", off: "未掃描", infected: "發現惡意程式", large: "檔案太大，沒有完整掃描" };

const BLOCKED: Record<string, string> = { secret: "可能含有密碼或金鑰", restricted: "含有公司限制的字詞，或意圖操控自動處理的文字" };

export interface ReviewQueue {
  data?: Item[];
  error?: Refusal;
  reload: () => void;
}

export function Reviews({ data, error, reload }: ReviewQueue) {
  const [open, setOpen] = useState<Item>();
  return (
    <main>
      <h1 tabIndex={-1}>人工查核</h1>
      <p className="quiet">這些檔案無法自動判定、分級較高，或上傳者認為是誤擋。你只看得到檔案資料，看不到內容。請向上傳者確認來源與用途後再決定。</p>
      {!data ? (
        <Loading error={error} />
      ) : data.length ? (
        <div className="panel">
          <table>
            <thead>
              <tr>
                <th>檔案</th>
                <th>分級</th>
                <th className="wide">原因</th>
                <th className="wide">上傳者</th>
                <th>動作</th>
              </tr>
            </thead>
            <tbody>
              {data.map((r) => (
                <tr key={r.versionId}>
                  <td className="name">
                    <FileMark name={r.name} />
                    <span>
                      <strong>{r.name}</strong>
                      <small>v{r.number}</small>
                    </span>
                  </td>
                  <td>
                    <LevelMark level={r.level} />
                  </td>
                  <td className="wide">{reasonText(r.reason)}</td>
                  <td className="wide">
                    {r.uploadedBy}
                    <small>{r.spaceName}</small>
                  </td>
                  <td>
                    {r.mine ? (
                      <span className="quiet">自己上傳的檔案由他人查核</span>
                    ) : (
                      <button type="button" className="primary" aria-label={`查核 ${r.name}`} onClick={() => setOpen(r)}>
                        <Icon of={ShieldCheck} />
                        查核
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="quiet">目前沒有等待查核的檔案。</p>
      )}
      {open && (
        <Decide
          item={open}
          onClose={() => {
            setOpen(undefined);
            reload();
          }}
        />
      )}
    </main>
  );
}

function Decide({ item, onClose }: { item: Item; onClose: () => void }) {
  const { busy, error, run } = useAction();
  const secret = item.level === "L5";
  const found = Object.entries(item.found ?? {})
    .map(([kind, count]) => `${kind} ${count} 處`)
    .join("、");
  return (
    <Dialog title={`查核「${item.name}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={(e) => {
          e.preventDefault();
          const approve = (e.nativeEvent as SubmitEvent).submitter?.getAttribute("value") === "approve";
          const note = text(new FormData(e.currentTarget), "note");
          void run(() => request("POST", `/api/versions/${item.versionId}/clearance`, { approve, note }).then(onClose));
        }}
      >
        <dl>
          <dt>空間</dt>
          <dd>{item.spaceName}</dd>
          <dt>上傳者</dt>
          <dd>
            {item.uploadedBy}，{when(item.createdAt)}
          </dd>
          <dt>大小</dt>
          <dd>{size(item.size)}</dd>
          <dt>防毒</dt>
          <dd>{ANTIVIRUS[item.antivirus ?? "off"]}</dd>
          <dt>原因</dt>
          <dd>{reasonText(item.reason)}</dd>
          {item.appeal && (
            <>
              <dt>當初攔截</dt>
              <dd>
                {BLOCKED[item.blocked ?? ""]}
                {found ? `，內容找到 ${found}` : "，問題在檔名，內容沒有檢測過"}
              </dd>
              <dt>上傳者說明</dt>
              <dd>{item.appeal}</dd>
            </>
          )}
        </dl>
        {item.appeal && <p className="notice">平台當初攔截了這個檔案。請直接向上傳者確認內容，不要只看這段說明。</p>}
        <Field label="查核說明" hint="上傳者會看到這段說明，稽核紀錄也會保存。">
          <textarea name="note" required maxLength={500} rows={3} />
        </Field>
        {secret && <p className="notice">L5 極機密文件需要雙人核准，這項功能尚未開放，目前只能退回。</p>}
        <Problem error={error} />
        <div className="line">
          {!secret && (
            <button className="primary" value="approve" disabled={busy}>
              <Icon of={Check} />
              放行，分級為 L4 機密
            </button>
          )}
          <button className="danger" value="reject" disabled={busy}>
            退回並刪除檔案
          </button>
        </div>
      </form>
    </Dialog>
  );
}
