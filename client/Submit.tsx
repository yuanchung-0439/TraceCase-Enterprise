import { useState } from "react";
import { Check, Copy, Send } from "lucide-react";
import { request, type S } from "./api";
import { announce } from "./live";
import { SEAL, type Step, Trail } from "./Trail";
import { Dialog, Field, Icon, LevelMark, levelName, Loading, Problem, text, today, useAction, useData } from "./ui";

type Kind = Exclude<S<"ApprovalKind">, "Destroy">;
type Doc = S<"DocumentView">;
type Version = S<"VersionView">;

const LEVELS = ["L1", "L2", "L3", "L4", "L5"] as const;

const plan = (steps: S<"PreviewStep">[], seal: boolean): Step[] => [
  ...steps.map((s): Step => {
    const either = s.mode === "Any" && s.people.length > 1;
    return {
      state: "wait",
      name: s.name,
      lines: [{ who: s.people.map((p) => p.name).join(either ? "或" : "、"), note: `${either ? "任一人核准即可，" : ""}${s.dueDays} 個工作日內` }],
    };
  }),
  ...(seal ? [{ state: "gold" as const, name: SEAL, lines: [{ who: "平台自動蓋上公司數位簽章", note: "全部核准後" }] }] : []),
];

/** Asks for something that others must approve, and shows beforehand who they are. */
export function RequestDialog({ kind, doc, version, onClose, onSent }: { kind: Kind; doc: Doc; version: Version; onClose: () => void; onSent: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [later, setLater] = useState(false);
  const [amount, setAmount] = useState("");
  const [address, setAddress] = useState<string>();
  const level = doc.level;
  // Public files need nobody's approval to be handed out.
  const direct = kind === "External" && level === "L1";
  const route = useData<S<"PreviewStep">[]>(direct ? null : `/api/approvals/preview-route?kind=${kind}&versionId=${version.id}${amount ? `&amount=${amount}` : ""}`);
  const title = {
    Publish: `送審「${doc.name}」v${version.number}`,
    Download: `申請下載「${doc.name}」`,
    LowerLevel: "申請調降分級",
    External: `對外分享「${doc.name}」`,
  }[kind];
  if (address) return <LinkAddress url={address} onClose={onClose} />;
  return (
    <Dialog title={title} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          const reason = text(form, "reason");
          const external = { recipient: text(form, "recipient"), until: text(form, "until"), downloads: Number(text(form, "downloads")) };
          if (direct) {
            const made = await request<S<"LinkAddress">>("POST", `/api/versions/${version.id}/links`, external);
            announce();
            return setAddress(made.url);
          }
          const terms = {
            Publish: later ? { effectiveOn: text(form, "from") } : null,
            Download: null,
            LowerLevel: { level: text(form, "level") },
            External: external,
          }[kind];
          await request("POST", "/api/approvals", { kind, versionId: version.id, reason, amount: amount ? Number(amount) : null, terms });
          announce();
          onSent();
          onClose();
        })}
      >
        {kind === "Download" && (
          <p>
            <LevelMark level={level} /> 文件需要核准才能下載。核准後 15 分鐘內可以下載一次，平台會通知你。
          </p>
        )}
        {kind === "LowerLevel" && (
          <>
            <p>
              目前是 <LevelMark level={level} />。調降後，看得到文件的人會依新的分級下載。
            </p>
            <Field label="調降為">
              <select name="level">
                {LEVELS.slice(0, LEVELS.indexOf(level))
                  .reverse()
                  .map((l) => (
                    <option key={l} value={l}>
                      {levelName(l)}
                    </option>
                  ))}
              </select>
            </Field>
          </>
        )}
        {kind === "External" && (
          <>
            <p>{direct ? "會產生一個下載連結" : "核准後會產生一個下載連結"}，收件人不需要帳號。連結只能下載這個版本。</p>
            <Field label="收件人" hint="只留在平台紀錄，收件人不會看到。">
              <input name="recipient" required maxLength={200} placeholder="例如：乙公司，林小姐" />
            </Field>
            <div className="line">
              <Field label="有效到">
                <input name="until" type="date" required min={today()} defaultValue={today(7)} />
              </Field>
              <Field label="最多下載次數">
                <input name="downloads" type="number" required min={1} max={100} defaultValue={5} />
              </Field>
            </div>
          </>
        )}
        {!direct && (
          <Field
            label={{ Publish: "送件說明", Download: "用途", LowerLevel: "原因", External: "用途" }[kind]}
            hint={{ Publish: undefined, Download: "核准的人會看到，稽核紀錄也會保存。", LowerLevel: "請說明為什麼原本的分級過高。", External: undefined }[kind]}
          >
            <textarea name="reason" required maxLength={1000} rows={2} />
          </Field>
        )}
        {kind === "Publish" && (
          <div className="line">
            <Field label="生效時間">
              <select value={later ? "date" : "now"} onChange={(e) => setLater(e.target.value === "date")}>
                <option value="now">核准後立即生效</option>
                <option value="date">指定日期</option>
              </select>
            </Field>
            {later && (
              <Field label="生效日期">
                <input name="from" type="date" required min={today()} />
              </Field>
            )}
            <Field label="金額（可不填）">
              <input type="number" min={0} step="any" inputMode="decimal" onBlur={(e) => setAmount(e.target.value)} />
            </Field>
          </div>
        )}
        {!direct && (
          <section className="ahead">
            <h3>會依序經過</h3>
            {route.data ? <Trail steps={plan(route.data, kind === "Publish" && doc.type?.signature === "S2")} label="會經過的關卡" /> : <Loading error={route.error} />}
          </section>
        )}
        {kind === "Publish" && <p className="quiet">審核期間不能修改或搬移這份文件。需要修改時可以先撤回。</p>}
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy || (!direct && !route.data)}>
            <Icon of={Send} />
            {direct ? "產生連結" : kind === "Publish" ? "送審" : "送出申請"}
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

/** The address is not stored anywhere, so this is the one time to copy it. */
export function LinkAddress({ url, onClose }: { url: string; onClose: () => void }) {
  const [copied, setCopied] = useState(false);
  return (
    <Dialog title="下載連結" onClose={onClose}>
      <div className="stack">
        <p>把這個網址交給收件人。關閉後平台不會再顯示同一個網址。</p>
        <Field label="下載連結">
          <input readOnly value={url} onFocus={(e) => e.target.select()} />
        </Field>
        <div className="line">
          <button type="button" className="primary" onClick={() => void navigator.clipboard.writeText(url).then(() => setCopied(true))}>
            <Icon of={copied ? Check : Copy} />
            {copied ? "已複製" : "複製連結"}
          </button>
          <button type="button" onClick={onClose}>
            完成
          </button>
        </div>
      </div>
    </Dialog>
  );
}
