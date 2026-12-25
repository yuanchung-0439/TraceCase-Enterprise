import { useState } from "react";
import { Archive, ArchiveRestore, CalendarClock, Check, FileX2, Scale, Send, UserCheck } from "lucide-react";
import { request, type S } from "./api";
import { announce } from "./live";
import { PersonPicker, type Principal } from "./PersonPicker";
import { plan } from "./Submit";
import { Strip, Trail } from "./Trail";
import { Avatar, day, Dialog, dueOn, Field, FileMark, Icon, isOverdue, Link, Loading, Problem, Rings, size, text, today, useAction, useData, when } from "./ui";

type Doc = S<"DocumentView">;
type Ending = "archive" | "unarchive" | "destroy" | "review";

/** Whoever answers for the document is asked a month before the day. */
const reviewDue = (doc: Doc, me: S<"MeView">) => !!doc.nextReviewOn && doc.nextReviewOn <= today(30) && (doc.responsible.id === me.id || doc.actions.includes("manage"));

/** Only what is out of force for good can be put away. */
export const archivable = (doc: Doc) =>
  doc.actions.includes("manage") && !!doc.type && !doc.archivedAt && doc.versions.some((v) => v.stage === "Retired") && !doc.versions.some((v) => ["InReview", "Approved", "Effective"].includes(v.stage));

/** What keeping, reviewing and ending mean for the open document. */
export function KeepStrip({ doc, me, asked, onAct }: { doc: Doc; me: S<"MeView">; asked: boolean; onAct: (what: Ending) => void }) {
  return (
    <>
      {doc.held && (
        <Strip icon={Scale} tone="gold">
          <strong>這份文件受法務保留。</strong>可以閱讀，但不能刪除、銷毀或變更類型。原因請洽文管人員。
        </Strip>
      )}
      {doc.archivedAt &&
        (asked ? (
          <Strip icon={Send}>
            <strong>銷毀申請已送出。</strong>核准後平台會刪除所有版本，並留下銷毀證明。
          </Strip>
        ) : (
          <Strip
            icon={Archive}
            action={
              doc.actions.includes("manage") &&
              !doc.held &&
              (doc.keeping !== "NoRule" || !doc.type) && (
                <button type="button" className="danger" onClick={() => onAct("destroy")}>
                  <Icon of={FileX2} />
                  申請銷毀
                </button>
              )
            }
          >
            <strong>已封存，只能閱讀。</strong>
            {doc.keeping === "NoRule" && doc.type && "這個類型還沒有設定保存期限，要請文管人員設定後才能申請銷毀。"}
            {doc.keeping === "NeverInForce" && "它沒有生效過，沒有保存期限。"}
            {doc.retainUntil && (doc.retainUntil <= today() ? `保存期限在 ${day(doc.retainUntil)} 屆滿，可以申請銷毀。` : `要保存到 ${day(doc.retainUntil)}，在那之前不能銷毀。`)}
          </Strip>
        ))}
      {reviewDue(doc, me) && (
        <Strip
          icon={CalendarClock}
          tone="gold"
          action={
            <button type="button" className="primary" onClick={() => onAct("review")}>
              <Icon of={Check} />
              確認續用
            </button>
          }
        >
          <strong>{doc.nextReviewOn! <= today() ? `這份文件${day(doc.nextReviewOn!)}該複審。` : `這份文件要在 ${day(doc.nextReviewOn!)}前複審。`}</strong>
          內容仍然適用就確認續用，需要修改就上傳新版。
        </Strip>
      )}
    </>
  );
}

export function KeepDialog({ what, doc, onClose, onDone }: { what: Ending; doc: Doc; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const send = (path: string, body?: object) =>
    onSubmit(async () => {
      await request("POST", `/api/documents/${doc.id}/${path}`, body);
      onDone();
      onClose();
    });
  if (what === "destroy") return <DestroyDialog id={doc.id} name={doc.name} versionId={doc.versions[0]!.id} onClose={onClose} onSent={onDone} />;
  if (what === "review")
    return (
      <Dialog title="確認繼續使用" onClose={onClose}>
        <form
          className="stack"
          onSubmit={onSubmit(async (form) => {
            await request("POST", `/api/documents/${doc.id}/review`, { note: text(form, "note") });
            announce();
            onDone();
            onClose();
          })}
        >
          <p>你確認 v{doc.effectiveVersion} 的內容仍然適用。下一次複審會從今天重新計算。</p>
          <Field label="複審說明" hint="會寫入文件紀錄。">
            <textarea name="note" required maxLength={500} rows={3} />
          </Field>
          <Problem error={error} />
          <div className="line">
            <button className="primary" disabled={busy}>
              <Icon of={Check} />
              確認續用
            </button>
            <button type="button" onClick={onClose}>
              取消
            </button>
          </div>
        </form>
      </Dialog>
    );
  const away = what === "archive";
  return (
    <Dialog title={away ? `封存「${doc.name}」` : `取消封存「${doc.name}」`} onClose={onClose}>
      <form className="stack" onSubmit={send(what)}>
        <p>{away ? "封存後只能閱讀，不能上傳新版。原本看得到的人不變，需要時可以取消封存。" : "文件會回到原本的狀態，可以再上傳新版並送審。"}</p>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            <Icon of={away ? Archive : ArchiveRestore} />
            {away ? "封存" : "取消封存"}
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

/** From the recycle bin the route cannot be shown, because the document no longer opens. */
export function DestroyDialog({ id, name, versionId, onClose, onSent }: { id: string; name: string; versionId?: string; onClose: () => void; onSent: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const route = useData<S<"PreviewStep">[]>(versionId ? `/api/approvals/preview-route?kind=Destroy&versionId=${versionId}` : null);
  return (
    <Dialog title={`申請銷毀「${name}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/documents/${id}/destroy`, { note: text(form, "note") });
          announce();
          onSent();
          onClose();
        })}
      >
        <p>
          <strong>銷毀後無法救回。</strong>所有版本、預覽和搜尋資料都會刪除，只留下銷毀證明。
        </p>
        <Field label="原因">
          <textarea name="note" required maxLength={500} rows={2} />
        </Field>
        {versionId ? (
          <section className="ahead">
            <h3>會依序經過</h3>
            {route.data ? (
              <Trail steps={[...plan(route.data), { state: "wait", name: "銷毀", lines: [{ who: "平台自動執行", note: "完成後產生銷毀證明" }] }]} label="會經過的關卡" />
            ) : (
              <Loading error={route.error} />
            )}
          </section>
        ) : (
          <p className="quiet">申請要經過核准，核准的人不會看到文件內容。</p>
        )}
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy || (!!versionId && !route.data)}>
            <Icon of={Send} />
            送出申請
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

/** What is left of a destroyed document. */
export function Certificate({ of: c }: { of: S<"CertificateView"> }) {
  const versions = c.versions as unknown as { number: number; sha256: string | null; size: number; uploadedAt: string }[];
  return (
    <article className="certificate" aria-label="銷毀證明">
      <Rings tones="jajg" className="pale" />
      <h2>銷毀證明</h2>
      <dl>
        <dt>文件</dt>
        <dd>
          <strong>{c.name}</strong>
        </dd>
        <dt>類型</dt>
        <dd>{c.type ?? "沒有類型"}</dd>
        <dt>原屬空間</dt>
        <dd>{c.spaceName}</dd>
        <dt>原因</dt>
        <dd className="said">{c.reason}</dd>
        <dt>申請人</dt>
        <dd>{c.requestedBy}</dd>
        <dt>核准人</dt>
        <dd>{c.approvedBy.join("、")}</dd>
        <dt>銷毀時間</dt>
        <dd>{when(c.at)}</dd>
        <dt>備份</dt>
        <dd>{c.backups}</dd>
      </dl>
      <ul className="digests" aria-label="已銷毀的版本">
        {versions.map((v) => (
          <li key={v.number}>
            <strong>v{v.number}</strong>
            <span>
              {size(v.size)}，{when(v.uploadedAt)} 上傳
            </span>
            <code>{v.sha256 ?? "沒有完成上傳"}</code>
          </li>
        ))}
      </ul>
      <small>每個版本列出內容摘要（SHA-256）。它可以確認外流的檔案是不是這份文件，但無法還原內容。</small>
    </article>
  );
}

export function DueReviews({ items }: { items: S<"DueReview">[] }) {
  return (
    <section aria-label="該複審的文件">
      <h2>該複審的文件</h2>
      <ul className="panel tasks">
        {items.map((d) => (
          <li key={d.id}>
            <FileMark name={d.name} />
            <span className="what">
              <strong>{d.name}</strong>
              <small className={isOverdue(d.nextReviewOn) ? "late" : undefined}>{dueOn(d.nextReviewOn)}</small>
            </span>
            <Link className="button" href={`/documents/${d.id}`} aria-label={`複審 ${d.name}`}>
              複審
            </Link>
          </li>
        ))}
      </ul>
    </section>
  );
}

export function Leavers({ items, reload }: { items: S<"HandoverView">[]; reload: () => void }) {
  const [open, setOpen] = useState<S<"HandoverView">>();
  return (
    <section aria-label="等你安排接手">
      <h2>等你安排接手</h2>
      <ul className="panel tasks">
        {items.map((h) => (
          <li key={h.id}>
            <Avatar name={h.person.name} />
            <span className="what">
              <strong>
                {h.person.name}
                {left(h)}
              </strong>
              <small>{h.count ? `${h.count} 份文件需要新的責任人` : "還有沒完成的交辦事項"}</small>
            </span>
            <button type="button" aria-label={`安排接手 ${h.person.name} 的文件`} onClick={() => setOpen(h)}>
              <Icon of={UserCheck} />
              安排接手
            </button>
          </li>
        ))}
      </ul>
      {open && <HandoverDialog of={open} onClose={() => setOpen(undefined)} onDone={reload} />}
    </section>
  );
}
const left = (h: S<"HandoverView">) => (h.kind === "Left" ? "已離職" : `已調離${h.department ?? "原部門"}`);

const FIRST = 3;
function HandoverDialog({ of: h, onClose, onDone }: { of: S<"HandoverView">; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [who, setWho] = useState<Principal | null>(null);
  const [all, setAll] = useState(false);
  const shown = all ? h.documents : h.documents.slice(0, FIRST);
  return (
    <Dialog title={`安排${h.person.name}的文件`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async () => {
          await request("POST", `/api/handovers/${h.id}`, { successorId: who!.id });
          onDone();
          onClose();
        })}
      >
        <p>
          {h.person.name}
          {left(h)}
          {h.count > 0 && `，留下 ${h.count} 份由這位同仁負責的文件`}。選好的人會成為責任人
          {h.kind === "Left" && "，也會收到個人空間裡的文件和沒完成的交辦"}。
        </p>
        <PersonPicker label="接手人" value={who} onChange={setWho} peopleOnly />
        {h.count > 0 && (
          <div className="terms">
            <strong>會交接的文件</strong>
            <ul>
              {shown.map((d) => (
                <li key={d.id}>
                  <FileMark name={d.name} />
                  <span>
                    {d.name}
                    <small>{d.spaceName ?? "個人空間"}</small>
                  </span>
                </li>
              ))}
            </ul>
            {!all && h.documents.length > FIRST && (
              <button type="button" className="plain" onClick={() => setAll(true)}>
                顯示其他 {h.documents.length - FIRST} 份
              </button>
            )}
            {all && h.count > h.documents.length && <small>這裡只列出前 {h.documents.length} 份，其餘也會一起交接。</small>}
          </div>
        )}
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy || !who}>
            <Icon of={UserCheck} />
            {who ? `交給${who.name}` : "選擇接手人"}
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}
