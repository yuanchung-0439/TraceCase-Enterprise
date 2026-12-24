import { useState } from "react";
import { request, type S } from "../api";
import { PersonPicker, type Principal } from "../PersonPicker";
import { Avatar, day, Field, Loading, Problem, text, today, useAction, useData } from "../ui";

const MODES: [S<"MailMode">, string, string][] = [
  ["Immediate", "立即寄送", "每次有事情等你處理就寄一封。"],
  ["Daily", "每天一封", "早上 8 點寄出前一天的通知。"],
  ["Off", "不寄郵件", "通知仍會出現在平台上。"],
];

export function Personal({ me, reload }: { me: S<"MeView">; reload: () => void }) {
  return (
    <main>
      <h1 tabIndex={-1}>個人設定</h1>
      <div className="boxes">
        <Delegates />
        <Mail me={me} reload={reload} />
      </div>
    </main>
  );
}

function Delegates() {
  const { data, error, reload } = useData<S<"DelegationView">[]>("/api/me/delegations");
  const change = useAction();
  const [who, setWho] = useState<Principal | null>(null);
  const save = (list: { delegateId: string; from: string; to: string }[]) => request("PUT", "/api/me/delegations", list).then(reload);
  const now = data?.map((d) => ({ delegateId: d.delegate.id, from: d.from, to: d.to })) ?? [];
  return (
    <section>
      <header>
        <h2>代理人</h2>
        <p className="quiet">不在的期間，由代理人代替你簽核。你仍然看得到，也可以自己處理。</p>
      </header>
      <form
        className="stack"
        onSubmit={change.onSubmit(async (form) => {
          if (!who) return;
          await save([...now, { delegateId: who.id, from: text(form, "from"), to: text(form, "to") }]);
          setWho(null);
        })}
      >
        <PersonPicker key={now.length} label="代理人" value={who} onChange={setWho} peopleOnly />
        <div className="line">
          <Field label="從">
            <input name="from" type="date" required defaultValue={today()} />
          </Field>
          <Field label="到">
            <input name="to" type="date" required min={today()} />
          </Field>
        </div>
        <Problem error={change.error} />
        <button className="primary" disabled={!who || !data || change.busy}>
          儲存代理人
        </button>
      </form>
      {!data ? (
        <Loading error={error} />
      ) : (
        data.length > 0 && (
          <ul className="members">
            {data.map((d, i) => (
              <li key={i}>
                <Avatar name={d.delegate.name} />
                <span>
                  <strong>{d.delegate.name}</strong>
                  <small>
                    {day(d.from)} 至 {day(d.to)}
                    {d.to < today() && "，已結束"}
                  </small>
                </span>
                <button type="button" className="plain" aria-label={`移除 ${d.delegate.name}`} disabled={change.busy} onClick={() => void change.run(() => save(now.filter((_, n) => n !== i)))}>
                  移除
                </button>
              </li>
            ))}
          </ul>
        )
      )}
      <small>代理人核准的案件會註明是代理你。需要特定職責的關卡，代理人也要有同樣的職責。</small>
    </section>
  );
}

function Mail({ me, reload }: { me: S<"MeView">; reload: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [saved, setSaved] = useState(false);
  return (
    <section>
      <header>
        <h2>郵件通知</h2>
        <p className="quiet">{me.email ? `寄到 ${me.email}。地址有誤請洽平台管理員。` : "你的帳號還沒有郵件地址，所以只會在平台上通知。請洽平台管理員設定。"}</p>
      </header>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          setSaved(false);
          await request("PUT", "/api/me/mail", { mode: text(form, "mode") });
          reload();
          setSaved(true);
        })}
      >
        <fieldset className="choices">
          <legend>有新的通知時</legend>
          {MODES.map(([mode, name, note]) => (
            <label key={mode}>
              <input type="radio" name="mode" value={mode} defaultChecked={mode === me.mailMode} />
              <span>
                <strong>{name}</strong>
                <small>{note}</small>
              </span>
            </label>
          ))}
        </fieldset>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            儲存郵件設定
          </button>
          <p role="status">{saved && "已儲存。"}</p>
        </div>
      </form>
      <small>郵件只有案件編號和連結，不會出現文件名稱或送件說明。</small>
    </section>
  );
}
