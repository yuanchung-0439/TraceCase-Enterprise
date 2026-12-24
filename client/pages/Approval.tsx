import { useRef, useState } from "react";
import { Check, Clock3, Download, FileText, FileX2, Link2, PenLine, Repeat, Stamp, TriangleAlert, Undo2, UserPlus } from "lucide-react";
import { request, type S } from "../api";
import { Confirm, returned } from "../Confirm";
import { Certificate } from "../Governance";
import { announce, useChanges } from "../live";
import { PersonPicker, type Principal } from "../PersonPicker";
import { LinkAddress } from "../Submit";
import { type Case, due, isLate, KindMark, stepsOf, Strip, Trail } from "../Trail";
import { day, Dialog, Field, FileButton, FileMark, Icon, levelName, Link, Loading, More, navigate, Problem, Rings, text, useAction, useData, when } from "../ui";
import { Pager, Preview } from "./Document";

type Level = S<"Level">;
interface Terms {
  effectiveOn?: string | null;
  level?: Level;
  from?: Level;
  detected?: Level | null;
  recipient?: string;
  until?: string;
  downloads?: number;
}

export function ApprovalPage({ id, me }: { id: string; me: S<"MeView"> }) {
  const { data, error, reload } = useData<Case>(`/api/approvals/${id}`, (a) => a.state === "Preparing" || a.state === "Signing");
  useChanges(reload);
  if (error?.status === 404)
    return (
      <main className="lost">
        <Rings tones="jajgj" className="pale" />
        <h1 tabIndex={-1}>找不到這個案件</h1>
        <p>案件可能已轉給其他人，或你沒有查看權限。</p>
        <Link className="button primary" href="/approvals">
          回到簽核
        </Link>
      </main>
    );
  if (!data)
    return (
      <main>
        <Loading error={error} />
      </main>
    );
  return <Opened a={data} me={me} reload={reload} />;
}

function Opened({ a, me, reload }: { a: Case; me: S<"MeView">; reload: () => void }) {
  const can = (action: string) => a.actions.includes(action);
  const [back] = useState(() => returned(me.id, a.id));
  const [dialog, setDialog] = useState<"approve" | "return" | "transfer" | "add" | "withdraw" | "decline" | undefined>(back === undefined ? undefined : "approve");
  const [address, setAddress] = useState<string>();
  const [changes, setChanges] = useState(false);
  const { busy, error, run } = useAction();
  const document = useData<S<"DocumentView">>(a.canRead ? `/api/documents/${a.documentId}` : null);
  const doc = document.data;
  const version = doc?.versions.find((v) => v.id === a.versionId);
  const terms = (a.terms ?? {}) as Terms;
  const decides = can("approve");
  const destroys = a.kind === "Destroy";
  const certificate = useData<S<"CertificateView">>(destroys && a.state === "Done" ? `/api/approvals/${a.id}/certificate` : null);
  // The final pages are not masked, so other readers see them only at levels that anyone may download.
  const final = a.rendition && version && (decides || version.level === "L1" || version.level === "L2") ? a.rendition : undefined;
  const close = () => setDialog(undefined);
  const leave = (to: string) => () => {
    announce();
    navigate(to);
  };
  return (
    <main className={`document ${decides ? "deciding" : ""}`}>
      <header className="place">
        <p>
          <Link href="/approvals">簽核</Link>
        </p>
        <div>
          <FileMark name={a.documentName} />
          <h1 tabIndex={-1}>{a.documentName}</h1>
        </div>
        {can("withdraw") && (
          <button type="button" onClick={() => setDialog("withdraw")}>
            <Icon of={Undo2} />
            撤回案件
          </button>
        )}
        {doc && !decides && (
          <Link className="button" href={`/documents/${a.documentId}`}>
            <Icon of={FileText} />
            開啟文件
          </Link>
        )}
        {can("sign") && (
          <button type="button" className="danger" onClick={() => setDialog("decline")}>
            <Icon of={Undo2} />
            不簽署
          </button>
        )}
        {can("link") && (
          <button type="button" className="primary" disabled={busy} onClick={() => void run(async () => setAddress((await request<S<"LinkAddress">>("POST", `/api/approvals/${a.id}/link`)).url))}>
            <Icon of={Link2} />
            取得連結
          </button>
        )}
        {decides && (
          <div className="decide">
            <button type="button" className="wide" onClick={() => setDialog("add")}>
              <Icon of={UserPlus} />
              加簽
            </button>
            <button type="button" className="wide" onClick={() => setDialog("transfer")}>
              <Icon of={Repeat} />
              轉派
            </button>
            <More className="narrow">
              <button type="button" onClick={() => setDialog("add")}>
                <Icon of={UserPlus} />
                加簽
              </button>
              <button type="button" onClick={() => setDialog("transfer")}>
                <Icon of={Repeat} />
                轉派
              </button>
            </More>
            <button type="button" className="danger" onClick={() => setDialog("return")}>
              <Icon of={Undo2} />
              退回
            </button>
            <button type="button" className={destroys ? "danger" : "primary"} onClick={() => setDialog("approve")}>
              <Icon of={destroys ? FileX2 : Check} />
              {destroys ? "同意銷毀" : "核准"}
            </button>
          </div>
        )}
      </header>
      <Problem error={error} />
      <State a={a} />
      {decides && destroys && (
        <Strip icon={TriangleAlert} tone="red">
          <strong>核准後會永久刪除這份文件。</strong>平台已確認可以銷毀，而且沒有受到保留。執行前會再確認一次。
        </Strip>
      )}
      <Signing a={a} me={me} reload={reload} />
      {final && (
        <div className="tools">
          {final.changes !== null && (
            <div className="toggle" role="group" aria-label="顯示方式">
              <button type="button" aria-pressed={!changes} onClick={() => setChanges(false)}>
                完整文件
              </button>
              <button type="button" aria-pressed={changes} onClick={() => setChanges(true)}>
                只看差異
              </button>
            </div>
          )}
          <p className="quiet">這是{a.companySignature ? "核准後會蓋章的" : a.signers.length ? "核准後要簽署的" : "送審的"}定稿，內容沒有遮罩。你看過的每一頁都會留下紀錄。</p>
        </div>
      )}
      <div className="open">
        {certificate.data ? (
          <Certificate of={certificate.data} />
        ) : version ? (
          <section className="preview" aria-label="文件預覽">
            <header className={version.level ?? undefined}>
              <span>{version.level && levelName(version.level)}</span>
              <span>
                v{a.versionNumber}
                {final && " 定稿"}
              </span>
            </header>
            {!final ? <Preview key={version.id} version={version} /> : changes ? <Changes id={a.id} before={doc?.effectiveVersion ?? null} /> : <FinalPages id={a.id} pages={final.pages} />}
          </section>
        ) : a.canRead && !document.error ? (
          <Loading />
        ) : (
          <section className="preview">
            <div className="blank">
              <h2>{destroys ? "你沒有這份文件的檢視權限" : "這裡不顯示文件內容"}</h2>
              <p>{destroys ? "銷毀申請不會讓簽核人看到內容。需要確認內容時，請洽申請人或部門主管。" : "你只看得到案件資料。輪到你簽核時，才能閱讀這份文件。"}</p>
            </div>
          </section>
        )}
        <aside aria-label="案件資訊">
          <dl>
            <dt>案件</dt>
            <dd>{a.number}</dd>
            <dt>送件人</dt>
            <dd>
              {a.requester.name}，{when(a.createdAt)}
            </dd>
            <dt>用途</dt>
            <dd>
              <KindMark kind={a.kind} />
              {a.kind === "Publish" && doc?.type?.name}，{destroys ? "所有版本" : `v${a.versionNumber}`}
            </dd>
            {a.kind === "Publish" && (
              <>
                <dt>生效日</dt>
                <dd>{terms.effectiveOn ? day(terms.effectiveOn) : "核准後立即生效"}</dd>
              </>
            )}
            {a.amount !== null && (
              <>
                <dt>金額</dt>
                <dd>新臺幣 {a.amount.toLocaleString("zh-TW")} 元</dd>
              </>
            )}
            {terms.from && terms.level && (
              <>
                <dt>分級</dt>
                <dd>
                  {levelName(terms.from)} 調降為 {levelName(terms.level)}
                </dd>
              </>
            )}
            {terms.recipient && (
              <>
                <dt>收件人</dt>
                <dd>{terms.recipient}</dd>
                <dt>連結</dt>
                <dd>
                  到 {day(terms.until!)}，最多下載 {terms.downloads} 次
                </dd>
              </>
            )}
          </dl>
          {terms.detected && terms.level && terms.level < terms.detected && <p className="notice">自動檢測的結果是 {levelName(terms.detected)}，這次申請低於檢測結果。請確認原因。</p>}
          <div>
            <p className="quiet">{destroys ? "原因" : "送件說明"}</p>
            <p className="said">{a.reason}</p>
          </div>
          <hr />
          <Trail steps={stepsOf(a)} label="簽核進度" />
          {decides && <small>核准代表你同意{PURPOSE[a.kind]}。平台會記錄你的帳號與時間，這不是你的個人電子簽章。</small>}
        </aside>
      </div>
      {dialog === "approve" && <Confirm me={me} about={a} comment={back} onClose={close} onDone={() => navigate("/approvals/finished")} />}
      {dialog === "return" && <Return a={a} onClose={close} onDone={leave("/approvals/finished")} />}
      {(dialog === "transfer" || dialog === "add") && (
        <Someone
          a={a}
          adds={dialog === "add"}
          onClose={close}
          onDone={() => {
            announce();
            close();
            if (dialog === "transfer") navigate("/approvals");
          }}
        />
      )}
      {dialog === "decline" && <Decline a={a} onClose={close} onDone={leave("/approvals/finished")} />}
      {dialog === "withdraw" && <Withdraw id={a.id} name={a.documentName} onClose={close} />}
      {address && <LinkAddress url={address} onClose={() => setAddress(undefined)} />}
    </main>
  );
}

const PURPOSE: Record<S<"ApprovalKind">, string> = { Publish: "發布這個版本", Download: "讓申請人下載這個檔案", LowerLevel: "調降這份文件的分級", External: "把這個版本交給外部收件人", Destroy: "永久刪除這份文件的所有版本" };

function State({ a }: { a: Case }) {
  const checking = a.state === "Signing" && a.signers.some((s) => s.state !== "Signed");
  if (checking) return null;
  if (a.state === "Preparing") return <Strip icon={Clock3}>正在產生定稿，完成後才會通知簽核人。</Strip>;
  if (a.state === "Signing")
    return (
      <Strip icon={Stamp} tone="gold">
        <strong>全部關卡已核准，{a.kind === "Destroy" ? "正在銷毀檔案。" : a.kind === "LowerLevel" ? "正在搬移檔案。" : a.signers.length ? "所有人都已簽署，正在完成。" : "正在蓋公司簽章。"}</strong>
        {a.problem ? `${a.problem} 恢復後會自動完成，不需要重新簽核。` : "完成後會自動更新。"}
      </Strip>
    );
  if (a.state === "Failed" || (a.state === "Returned" && a.problem))
    return (
      <Strip icon={TriangleAlert} tone="red">
        <strong>{a.state === "Failed" ? "這個案件無法繼續。" : a.signers.length ? "這個案件已退回。" : "平台已退回這個案件。"}</strong>
        {a.problem}
      </Strip>
    );
  if (a.state === "Open" && a.actions.includes("approve") && a.dueAt && isLate(a.dueAt))
    return (
      <Strip icon={TriangleAlert} tone="red">
        這個案件{due(a.dueAt)}，請盡快決定，或轉派給其他人。
      </Strip>
    );
  return null;
}

/** Signing with one's own card happens on one's own computer. The platform only hands out the file and checks what comes back. */
function Signing({ a, me, reload }: { a: Case; me: S<"MeView">; reload: () => void }) {
  const { busy, error, run } = useAction();
  const now = a.state === "Signing" && a.signers.find((s) => s.state === "Turn" || s.state === "Checking");
  if (!now) return null;
  const mine = now.person.id === me.id;
  if (now.state === "Checking") return <Strip icon={Clock3}>{mine ? "正在檢查你的簽章。你可以離開這一頁，有問題會通知你。" : `正在檢查${now.person.name}的簽章。`}</Strip>;
  if (!a.actions.includes("sign"))
    return (
      <Strip icon={PenLine} tone="gold">
        <strong>等待{now.person.name}用個人憑證簽署。</strong>全部簽完後會自動完成。
      </Strip>
    );
  const file = `/api/approvals/${a.id}/signing-file`;
  return (
    <>
      {now.problem ? (
        <Strip icon={TriangleAlert} tone="red">
          <strong>上次的檔案沒有被接受。</strong>
          {now.problemText}
        </Strip>
      ) : (
        <Strip icon={PenLine} tone="gold">
          <strong>輪到你簽署。</strong>平台不會接觸你的憑證密碼，簽署在你自己的電腦上完成。
        </Strip>
      )}
      <ol className="signing" aria-label="簽署步驟">
        <li>
          <div>
            <strong>下載待簽的 PDF</strong>
            <small>請用這個檔案，不要另外轉檔。</small>
          </div>
          <a className="button" href={file} download>
            <Icon of={Download} />
            下載 PDF
          </a>
        </li>
        <li>
          <div>
            <strong>用你的憑證簽署</strong>
            <small>在自己的電腦上，用發證機構的簽署軟體。能加時間戳記時請一併加上。</small>
          </div>
        </li>
        <li>
          <div>
            <strong>上傳簽好的檔案</strong>
            <small>平台會檢查憑證、內容和前面的簽章。</small>
          </div>
          <FileButton accept=".pdf" disabled={busy} onFiles={([signed]) => signed && void run(() => request("POST", `/api/approvals/${a.id}/signature`, signed).then(reload))}>
            上傳簽好的 PDF
          </FileButton>
        </li>
      </ol>
      <Problem error={error} />
    </>
  );
}

function Decline({ a, onClose, onDone }: { a: Case; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="不簽署這份文件" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/approvals/${a.id}/decline`, { comment: text(form, "comment") });
          onDone();
        })}
      >
        <p>案件會結束並退回給{a.requester.name}，已經簽好的部分不再有效。</p>
        <Field label="原因">
          <textarea name="comment" required maxLength={1000} rows={3} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy}>
            送出
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

/** What will be signed, page by page. The server notes who read which page. */
function FinalPages({ id, pages }: { id: string; pages: number }) {
  const [number, setNumber] = useState(1);
  const [failed, setFailed] = useState(false);
  const stage = useRef<HTMLDivElement>(null);
  const turn = (by: number) => {
    setFailed(false);
    setNumber(number + by);
    stage.current?.scrollTo(0, 0);
  };
  return (
    <>
      <div className="stage" ref={stage} tabIndex={0} role="region" aria-label={`第 ${number} 頁內容`}>
        {failed ? (
          <p className="problem" role="alert">
            這一頁無法顯示，請重新整理頁面。
          </p>
        ) : (
          <div className="paper final">
            <img key={number} src={`/api/approvals/${id}/pages/${number}`} alt={`第 ${number} 頁`} onError={() => setFailed(true)} />
          </div>
        )}
      </div>
      <Pager number={number} pages={pages} turn={turn} />
    </>
  );
}

function Changes({ id, before }: { id: string; before: number | null }) {
  const { data, error } = useData<S<"DiffView">>(`/api/approvals/${id}/diff`);
  return (
    <div className="stage" tabIndex={0} role="region" aria-label="與生效版的差異">
      {!data ? (
        <Loading error={error} />
      ) : (
        <div className="changes">
          <header>
            <h2>
              與生效中的{before ? ` v${before} ` : "版本"}相比，{data.changes.length ? `有 ${data.changes.length} 處不同` : "文字沒有不同"}
            </h2>
            {data.changes.length > 0 && (
              <p>
                <del>刪除的文字</del> <ins>新增的文字</ins>
              </p>
            )}
          </header>
          <ol>
            {data.changes.map((c, i) => (
              <li key={i}>
                <small>
                  第 {i + 1} 處，第 {c.page} 頁
                </small>
                <p>{c.parts.map((p, n) => (p.kind === "removed" ? <del key={n}>{p.text}</del> : p.kind === "added" ? <ins key={n}>{p.text}</ins> : <span key={n}>{p.text}</span>))}</p>
              </li>
            ))}
          </ol>
          {data.truncated && <p className="notice">差異太多，這裡只列出一部分。請閱讀完整文件。</p>}
          <p>這裡只比較文字。圖片、表格外觀與格式的改變，請看完整文件。</p>
        </div>
      )}
    </div>
  );
}

function Return({ a, onClose, onDone }: { a: Case; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [to, setTo] = useState("");
  const before = a.steps.filter((s) => s.order < a.currentStep);
  return (
    <Dialog title={`退回「${a.documentName}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/approvals/${a.id}/return`, { comment: text(form, "comment"), toStep: to ? Number(to) : null });
          onDone();
        })}
      >
        {before.length > 0 && (
          <Field label="退回到">
            <select value={to} onChange={(e) => setTo(e.target.value)}>
              <option value="">送件人，案件結束</option>
              {before.map((s) => (
                <option key={s.order} value={s.order}>
                  第 {s.order} 關「{s.name}」，重新決定
                </option>
              ))}
            </select>
          </Field>
        )}
        <Field label="退回原因" hint={to ? "那一關的簽核人和送件人會看到這段說明。" : "送件人會看到這段說明。"}>
          <textarea name="comment" required maxLength={1000} rows={3} />
        </Field>
        <p>{to ? "從那一關開始，所有人要重新核准。" : `案件會結束，${a.requester.name}修正後要重新送出。`}</p>
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy}>
            <Icon of={Undo2} />
            退回案件
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function Someone({ a, adds, onClose, onDone }: { a: Case; adds: boolean; onClose: () => void; onDone: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const [who, setWho] = useState<Principal | null>(null);
  return (
    <Dialog title={adds ? "在這一關加簽" : "轉派給其他人"} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          if (!who) return;
          await request("POST", `/api/approvals/${a.id}/${adds ? "add" : "transfer"}`, { personId: who.id, ...(!adds && { comment: text(form, "comment") }) });
          onDone();
        })}
      >
        <p>{adds ? "加簽的人也必須核准，案件才會往下一關。你仍然需要自己核准。" : "由對方代替你決定，這個案件會離開你的待辦。原本的安排仍留在紀錄裡。"}</p>
        <PersonPicker label={adds ? "加簽給" : "轉派給"} value={who} onChange={setWho} peopleOnly />
        {!adds && (
          <Field label="原因">
            <textarea name="comment" required maxLength={1000} rows={2} />
          </Field>
        )}
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy || !who}>
            <Icon of={adds ? UserPlus : Repeat} />
            {adds ? "加簽" : "轉派"}
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

export function Withdraw({ id, name, onClose }: { id: string; name: string; onClose: () => void }) {
  const { busy, error, run } = useAction();
  return (
    <Dialog title={`撤回「${name}」`} onClose={onClose}>
      <p>案件會結束，已經核准的關卡也不算數。之後可以重新送出。</p>
      <Problem error={error} />
      <div className="line">
        <button
          type="button"
          className="danger"
          disabled={busy}
          onClick={() =>
            void run(async () => {
              await request("POST", `/api/approvals/${id}/withdraw`);
              announce();
              onClose();
            })
          }
        >
          <Icon of={Undo2} />
          撤回案件
        </button>
        <button type="button" onClick={onClose}>
          取消
        </button>
      </div>
    </Dialog>
  );
}
