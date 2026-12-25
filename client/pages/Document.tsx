import { type KeyboardEvent, type ReactNode, useEffect, useRef, useState } from "react";
import { Archive, ArchiveRestore, BadgeCheck, Ban, Calendar, ChevronLeft, ChevronRight, Clock3, Download, History, Link2, Lock, Monitor, Pencil, PenLine, Send, ShieldCheck, SquarePen, Stamp, Trash2, TriangleAlert, Undo2 } from "lucide-react";
import { type Refusal, request, type S } from "../api";
import { Discussion } from "../Discussion";
import { CheckOutDialog, EditStrip, situation } from "../Editing";
import { actionName, facts, resultName } from "../events";
import { archivable, KeepDialog, KeepStrip } from "../Governance";
import { announce, useChanges } from "../live";
import { Members } from "../Members";
import { PersonPicker, type Principal } from "../PersonPicker";
import type { Place } from "../Side";
import { RequestDialog } from "../Submit";
import { type Case, period, StageMark, stepsOf, Strip, Trail } from "../Trail";
import {
  day,
  Dialog,
  download,
  Field,
  FileButton,
  FileMark,
  Icon,
  LevelMark,
  levelName,
  Link,
  Loading,
  More,
  navigate,
  Problem,
  reasonText,
  Rings,
  SafetyIcon,
  SafetyMark,
  size,
  text,
  useAction,
  useData,
  useNarrow,
  when,
} from "../ui";
import { add, useUploadProgress } from "../uploads";
import { Withdraw } from "./Approval";
import { ExternalLinks } from "./External";
import { FolderOptions } from "./Files";

type Doc = S<"DocumentView">;
type Version = S<"VersionView">;

interface Opening {
  id: string;
  me: S<"MeView">;
  spaces?: S<"SpaceView">[];
  onPlace: (place?: Place) => void;
  /** Where a link leads inside the document: v and page, or talk. */
  open: URLSearchParams;
  /** Why the online editor sent this person back. */
  refusal?: Refusal;
  onSettled: () => void;
}
export function DocumentPage({ id, me, spaces, onPlace, open, refusal, onSettled }: Opening) {
  // A pass for one download ends by itself, so the page keeps looking while there is one.
  const { data: doc, error, reload } = useData<Doc>(`/api/documents/${id}`, (d) => d.versions.some((v) => v.safety === "Checking" || v.preview === "Rendering" || v.downloadUntil) || d.editing?.state === "Open");
  useChanges(reload);
  const progress = useUploadProgress();
  useEffect(reload, [progress, reload]);
  const { spaceId, folderId } = doc ?? {};
  useEffect(() => {
    onPlace({ spaceId, folderId });
    return () => onPlace(undefined);
  }, [spaceId, folderId, onPlace]);
  // Said once. The next attempt has its own answer.
  const settled = useRef(onSettled);
  settled.current = onSettled;
  useEffect(() => () => settled.current(), []);
  if (error?.status === 404)
    return (
      <main className="lost">
        <Rings tones="jajgj" className="pale" />
        <h1 tabIndex={-1}>找不到文件</h1>
        <p>這份文件可能已移除，或你沒有檢視權限。如果有人給你這個網址，請對方分享文件給你。</p>
        <Link className="button primary" href="/files">
          回到文件
        </Link>
      </main>
    );
  if (!doc)
    return (
      <main>
        <Loading error={error} />
      </main>
    );
  return <Opened doc={doc} me={me} open={open} refusal={refusal} reload={reload} inSpace={spaces?.some((s) => s.id === doc.spaceId) ?? false} />;
}

type Dialogs = "appeal" | "archive" | "unarchive" | "destroy" | "review" | "edit" | "checkOut" | "delete" | "retire" | "withdraw" | Exclude<S<"ApprovalKind">, "Destroy">;

function Opened({ doc, me, open, refusal, reload, inSpace }: { doc: Doc; me: S<"MeView">; open: URLSearchParams; refusal?: Refusal; reload: () => void; inSpace: boolean }) {
  const can = (action: string) => doc.actions.includes(action);
  const phone = useNarrow();
  const [chosen, setChosen] = useState(() => doc.versions.find((v) => String(v.number) === open.get("v"))?.id);
  const [dialog, setDialog] = useState<Dialogs>();
  const [purposeFor, setPurposeFor] = useState<{ version: Version; signed: boolean }>();
  const [asked, setAsked] = useState("");
  const { error, run } = useAction();
  const current = doc.versions.find((v) => v.number === doc.currentVersion);
  const version = doc.versions.find((v) => v.id === chosen) ?? current ?? doc.versions[0]!;
  const newest = doc.versions[0]!;
  const ending = doc.name.includes(".") ? doc.name.slice(doc.name.lastIndexOf(".")) : undefined;
  const about = useData<Case>(version.approvalId ? `/api/approvals/${version.approvalId}` : null, (a) => a.state === "Preparing" || a.state === "Signing");
  useChanges(about.reload);
  const state = about.data?.state;
  useEffect(reload, [state, reload]);
  const save = (v: Version, signed = false) => (doc.downloadRule === "Purpose" ? setPurposeFor({ version: v, signed }) : void run(() => download(v.id, undefined, signed).then(reload)));
  const close = () => setDialog(undefined);

  const needsPass = doc.downloadRule === "Approval" && !current?.downloadUntil;
  const reviewing = doc.versions.some((v) => v.stage === "InReview");
  const { blocked, joins, inside, fromEditor, pending } = situation(doc, me);
  const edits = can("edit") && !reviewing && !blocked;
  const taken = !!doc.checkOut?.mine;
  const down = refusal?.code === "editor_down";
  // On a phone the editor has no room, and while something is being inspected there is nothing to start from.
  const online = can("edit") && can("editOnline") && !reviewing && !phone && !down && !taken && (joins || !blocked);
  const borrows = edits && !taken && !!current && !pending;
  const signing = doc.primaryAction === "sign" && doc.versions.find((v) => v.stage === "InReview")?.approvalId;
  const submits = doc.primaryAction === "submit";
  // One main action: what waits for this person comes first, then the signed file, then the next version.
  const takes = !signing && !submits && !taken && can("download") && !(down && borrows) && (!!current?.signedAt || (!edits && !joins) || doc.downloadRule === "Approval");
  const leads = !signing && !submits && !takes; // What changes the document is the main action.
  const stopped = !current && newest.safety === "Blocked";
  const upload = (second: boolean) =>
    edits && (
      <FileButton
        accept={ending}
        second={second}
        onFiles={(files) => {
          add(files, { spaceId: doc.spaceId, folderId: doc.folderId, documentId: doc.id, baseVersion: doc.currentVersion });
          setChosen(undefined);
        }}
      >
        {taken ? "上傳新版並歸還" : "上傳新版"}
      </FileButton>
    );
  const lowers = edits && !!current && doc.level !== "L1";
  const retires = can("manage") && (doc.effectiveVersion !== null || doc.versions.some((v) => v.stage === "Approved")) && !reviewing;

  return (
    <main className="document">
      <header className="place">
        <p>{inSpace ? <Link href={`/files/${doc.spaceId}${doc.folderId ? `/${doc.folderId}` : ""}`}>{doc.spaceName}</Link> : doc.spaceName}</p>
        <div>
          <FileMark name={doc.name} />
          <h1 tabIndex={-1}>{doc.name}</h1>
        </div>
        {lowers && doc.downloadRule === "Approval" && (
          <button type="button" onClick={() => setDialog("LowerLevel")}>
            <Icon of={ShieldCheck} />
            申請調降分級
          </button>
        )}
        {can("shareExternal") && (
          <button type="button" onClick={() => setDialog("External")}>
            <Icon of={Link2} />
            對外分享
          </button>
        )}
        {edits && (
          <More>
            {borrows && !(down && leads) && (
              <button type="button" onClick={() => setDialog("checkOut")}>
                <Icon of={Lock} />
                <span>
                  簽出編輯
                  <small>用自己電腦上的程式修改</small>
                </span>
              </button>
            )}
            <button type="button" onClick={() => setDialog("edit")}>
              <Icon of={Pencil} />
              文件資料
            </button>
            {lowers && doc.downloadRule !== "Approval" && (
              <button type="button" onClick={() => setDialog("LowerLevel")}>
                <Icon of={ShieldCheck} />
                申請調降分級
              </button>
            )}
            {retires && (
              <button type="button" onClick={() => setDialog("retire")}>
                <Icon of={Ban} />
                廢止
              </button>
            )}
            {archivable(doc) && (
              <button type="button" onClick={() => setDialog("archive")}>
                <Icon of={Archive} />
                封存
              </button>
            )}
            <button type="button" className="danger" onClick={() => setDialog("delete")}>
              <Icon of={Trash2} />
              刪除
            </button>
          </More>
        )}
        {doc.archivedAt && can("manage") && asked !== "destroy" && (
          <button type="button" onClick={() => setDialog("unarchive")}>
            <Icon of={ArchiveRestore} />
            取消封存
          </button>
        )}
        {!stopped && (takes || submits) && upload(true)}
        {about.data?.actions.includes("withdraw") && (
          <button type="button" onClick={() => setDialog("withdraw")}>
            <Icon of={Undo2} />
            撤回案件
          </button>
        )}
        {can("download") && (
          <button type="button" className={takes ? "primary" : undefined} onClick={() => (needsPass ? setDialog("Download") : save(current!, !!current!.signedAt))}>
            <Icon of={Download} />
            {needsPass ? "申請下載" : current!.signedAt ? (doc.type?.signature === "S3" ? "下載已簽署 PDF" : "下載已簽章 PDF") : "下載"}
          </button>
        )}
        {!stopped && leads && upload(online || (down && borrows))}
        {!stopped && signing && upload(true)}
        {down && borrows && (
          <button type="button" className={leads ? "primary" : undefined} onClick={() => setDialog("checkOut")}>
            <Icon of={Lock} />
            簽出編輯
          </button>
        )}
        {(online || (doc.checkOut && !taken && can("editOnline") && !phone)) && (
          <button type="button" className={leads && online ? "primary" : undefined} disabled={!online || (pending && !joins)} onClick={() => navigate(`/documents/${doc.id}/edit`)}>
            <Icon of={SquarePen} />
            {inside ? "繼續編輯" : joins && doc.editing!.editors.length ? "加入編輯" : "線上編輯"}
          </button>
        )}
        {submits && (
          <button type="button" className="primary" onClick={() => setDialog("Publish")}>
            <Icon of={Send} />
            送審
          </button>
        )}
        {signing && (
          <Link className="button primary" href={`/approvals/${signing}`}>
            <Icon of={Pencil} />
            {state === "Signing" ? "前往簽署" : "前往簽核"}
          </Link>
        )}
      </header>
      {phone && can("editOnline") && edits && (
        <p className="quiet aside">
          <Icon of={Monitor} />
          線上編輯需要使用電腦。在手機上可以預覽、留言和上傳新版。
        </p>
      )}
      <Problem error={error ?? (down ? undefined : refusal)} />
      <EditStrip doc={doc} me={me} down={down} reload={reload} manages={can("manage")} onCheckOut={borrows ? () => setDialog("checkOut") : undefined} />
      <KeepStrip doc={doc} me={me} asked={asked === "destroy"} onAct={setDialog} />
      <Situation doc={doc} version={version} about={about.data} choose={setChosen} />
      {doc.downloadRule === "Approval" &&
        can("download") &&
        (current!.downloadUntil ? (
          <Strip icon={Download}>
            <strong>已核准下載。</strong>請在 {when(current!.downloadUntil)} 前下載，只能下載一次。
          </Strip>
        ) : (
          asked === "Download" && <Strip icon={Clock3}>下載申請已送出，核准後平台會通知你。</Strip>
        ))}
      {(asked === "LowerLevel" || asked === "External") && <Strip icon={Clock3}>申請已送出，可以在「簽核」的「我送出的」查看進度。</Strip>}
      {version !== newest && newest.safety !== "Available" && !fromEditor && !doc.editing && (
        <p className="notice">
          v{newest.number} <SafetyMark safety={newest.safety} /> {newest.safety !== "Checking" && reasonText(newest.reason)}
          {newest.reviewNote && ` 查核說明：${newest.reviewNote}`}
          <Appeal version={newest} open={() => setDialog("appeal")} />
        </p>
      )}
      <div className="open">
        <section className="preview" aria-label="文件預覽">
          <header className={version.level ?? undefined}>
            <span>{version.level ? levelName(version.level) : "分級未定"}</span>
            <span>{doc.type ? `v${version.number}` : doc.spaceName}</span>
          </header>
          <Preview key={version.id + version.preview + version.safety} version={version} start={String(version.number) === open.get("v") ? Number(open.get("page")) : 1}>
            {version === newest && <Appeal version={version} open={() => setDialog("appeal")} />}
            {stopped && upload(false)}
          </Preview>
        </section>
        <Side doc={doc} version={version} about={about} choose={setChosen} save={can("download") && doc.downloadRule !== "Approval" ? save : undefined} mine={me.id === doc.responsible.id} talk={open.has("talk")} />
      </div>
      {dialog === "edit" && <EditDialog doc={doc} onClose={close} reload={reload} />}
      {dialog === "appeal" && <AppealDialog version={newest} onClose={close} />}
      {dialog === "checkOut" && (
        <CheckOutDialog
          doc={doc}
          onClose={close}
          onDone={() => {
            reload();
            if (needsPass) return setDialog("Download");
            close();
            save(current!);
          }}
        />
      )}
      {dialog === "delete" && (
        <Dialog title="刪除文件" onClose={close}>
          <p>「{doc.name}」與所有版本會移到回收桶，已分享的人也不能再開啟。有編輯權限的成員可以還原。</p>
          <div className="line">
            <button type="button" className="danger" onClick={() => void run(() => request("DELETE", `/api/documents/${doc.id}`).then(() => navigate(inSpace ? `/files/${doc.spaceId}` : "/")))}>
              移到回收桶
            </button>
            <button type="button" onClick={close}>
              取消
            </button>
          </div>
          <Problem error={error} />
        </Dialog>
      )}
      {(dialog === "archive" || dialog === "unarchive" || dialog === "destroy" || dialog === "review") && (
        <KeepDialog
          what={dialog}
          doc={doc}
          onClose={close}
          onDone={() => {
            setAsked(dialog);
            reload();
          }}
        />
      )}
      {dialog === "retire" && <Retire doc={doc} onClose={close} reload={reload} />}
      {dialog === "withdraw" && about.data && <Withdraw id={about.data.id} name={doc.name} onClose={close} />}
      {(dialog === "Publish" || dialog === "Download" || dialog === "LowerLevel" || dialog === "External") && (
        <RequestDialog
          kind={dialog}
          doc={doc}
          version={dialog === "Publish" ? doc.versions.find((v) => v.safety !== "Blocked")! : current!}
          onClose={close}
          onSent={() => {
            setAsked(dialog);
            reload();
          }}
        />
      )}
      {purposeFor && <PurposeDialog {...purposeFor} onClose={() => setPurposeFor(undefined)} />}
    </main>
  );
}

/** Where the version on screen stands between draft and in force. Documents without a type have no such thing. */
function Situation({ doc, version, about, choose }: { doc: Doc; version: Version; about?: Case; choose: (id: string) => void }) {
  if (!doc.type) return null;
  const effective = doc.effectiveVersion;
  if (version.stage === "InReview") {
    const signer = about?.state === "Signing" && about.signers.find((s) => s.state === "Turn" || s.state === "Checking");
    if (signer)
      return (
        <Strip icon={PenLine} tone="gold">
          <strong>{signer.state === "Turn" ? `全部關卡已核准，等待${signer.person.name}簽署。` : `正在檢查${signer.person.name}的簽章。`}</strong>
          全部簽完後會自動生效。
        </Strip>
      );
    if (about?.state === "Signing" || about?.state === "Failed")
      return (
        <Strip icon={about.state === "Failed" ? TriangleAlert : Stamp} tone={about.state === "Failed" ? "red" : "gold"}>
          <strong>{about.state === "Failed" ? "案件無法繼續。" : "全部關卡已核准，正在完成簽章。"}</strong>
          {about.problem} {about.state === "Signing" && "完成後會自動生效，不需要重新簽核。"}
        </Strip>
      );
    const now = about?.steps.find((s) => s.order === about.currentStep);
    const left = now?.seats.filter((x) => !x.replaced && !x.approved).map((x) => x.person.name) ?? [];
    return (
      <Strip icon={Clock3}>
        <strong>{about?.state === "Open" ? `審核中，等待${left.join(now!.mode === "Any" ? "或" : "、")}決定。` : "審核中，正在產生定稿。"}</strong>
        期間不能上傳新版、改名或搬移。
      </Strip>
    );
  }
  if (version.stage === "Approved" && version.effectiveOn)
    return (
      <Strip icon={Calendar}>
        <strong>已核准，{day(version.effectiveOn)} 自動生效。</strong>
        {effective && `在那之前，其他成員看到的仍是 v${effective}。`}
      </Strip>
    );
  // An archived document says so itself.
  if (version.stage === "Retired" && doc.archivedAt && !effective) return null;
  if (version.stage === "Retired")
    return (
      <Strip icon={History} action={effective ? <SeeVersion doc={doc} number={effective} choose={choose} label="查看生效版" /> : undefined}>
        {effective ? `這個版本已由 v${effective} 取代。` : "這份文件已廢止，其他成員看不到。"}
      </Strip>
    );
  if (version.stage === "Draft") {
    if (version.safety !== "Available") return null;
    if (about?.state === "Returned")
      return (
        <Strip icon={Undo2} tone="red" action={<Link href={`/approvals/${about.id}`}>查看原因</Link>}>
          <strong>案件已退回。</strong>修正後上傳新版，或直接重新送審。
        </Strip>
      );
    return <Strip icon={Pencil}>{effective ? `其他成員目前看到的是生效中的 v${effective}。這份草稿核准後才會取代它。` : "這份草稿只有編輯者看得到。核准並生效後，其他成員才能閱讀。"}</Strip>;
  }
  const next = doc.versions.find((v) => v.number > version.number && v.stage === "Draft" && v.safety === "Available");
  if (next)
    return (
      <Strip icon={Pencil} action={<SeeVersion doc={doc} number={next.number} choose={choose} label="查看草稿" />}>
        v{next.number} 草稿正在修改，只有編輯者看得到。
      </Strip>
    );
  if (version.signedAt && about?.signers.length)
    return (
      <Strip icon={BadgeCheck}>
        <strong>{about.signers.map((s) => s.person.name).join("和")}的簽章有效。</strong>
        {version.longTerm ? "已加上長期驗證資料，憑證到期後仍然可以證明。" : "下載後可用 PDF 閱讀軟體檢查。"}
      </Strip>
    );
  return version.signedAt ? (
    <Strip icon={BadgeCheck}>
      <strong>已蓋公司簽章。</strong>
      {when(version.signedAt)} 蓋章並通過驗證，下載後可用 PDF 閱讀軟體檢查內容有沒有更動。
    </Strip>
  ) : null;
}
const SeeVersion = ({ doc, number, choose, label }: { doc: Doc; number: number; choose: (id: string) => void; label: string }) => (
  <button type="button" onClick={() => choose(doc.versions.find((v) => v.number === number)!.id)}>
    {label}
  </button>
);

function Retire({ doc, onClose, reload }: { doc: Doc; onClose: () => void; reload: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const later = doc.versions.filter((v) => v.stage === "Approved" && v.number !== doc.effectiveVersion).map((v) => `v${v.number}`);
  return (
    <Dialog title={`廢止「${doc.name}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await request("POST", `/api/documents/${doc.id}/retire`, { reason: text(form, "reason") });
          reload();
          onClose();
        })}
      >
        <p>
          {doc.effectiveVersion && `v${doc.effectiveVersion} 會立即失效，其他成員不能再閱讀，對外連結也會停止。`}
          {later.length > 0 && `已核准、尚未生效的 ${later.join("、")} 會取消。`}
          需要恢復時，要重新送審新版。
        </p>
        <Field label="廢止原因" hint="會寫入文件紀錄。">
          <textarea name="reason" required maxLength={200} rows={2} />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="danger" disabled={busy}>
            <Icon of={Ban} />
            廢止
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function PurposeDialog({ version, signed, onClose }: { version: Version; signed: boolean; onClose: () => void }) {
  const { busy, error, onSubmit } = useAction();
  return (
    <Dialog title="下載敏感文件" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          await download(version.id, text(form, "purpose"), signed);
          onClose();
        })}
      >
        <p>{version.level && <LevelMark level={version.level} />} 文件的用途會寫入稽核紀錄。下載後請妥善保管，不再需要時刪除。</p>
        <Field label="下載用途">
          <input name="purpose" required maxLength={200} placeholder="例如：十二月份結帳核對" />
        </Field>
        <Problem error={error} />
        <div className="line">
          <button className="primary" disabled={busy}>
            <Icon of={Download} />
            下載
          </button>
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}

function EditDialog({ doc, onClose, reload }: { doc: Doc; onClose: () => void; reload: () => void }) {
  const { busy, error, onSubmit } = useAction();
  const folders = useData<S<"FolderView">[]>(`/api/spaces/${doc.spaceId}/folders`);
  const types = useData<S<"DocumentType">[]>("/api/document-types");
  const [responsible, setResponsible] = useState<Principal | null>({ kind: "Person", ...doc.responsible });
  if ((!folders.data && !folders.error) || (!types.data && !types.error)) return null;
  return (
    <Dialog title="文件資料" onClose={onClose}>
      <form
        className="stack"
        onSubmit={onSubmit(async (form) => {
          if (!responsible) return;
          await request(
            "PATCH",
            `/api/documents/${doc.id}`,
            // Someone who only received a share cannot see the folders, so the place stays as it is.
            { name: text(form, "name"), folderId: folders.data ? text(form, "folder") || null : doc.folderId, responsibleId: responsible.id, typeId: types.data ? text(form, "type") || null : (doc.type?.id ?? null) },
            doc.revision,
          );
          reload();
          onClose();
        })}
      >
        <Field label="名稱">
          <input name="name" required maxLength={180} defaultValue={doc.name} />
        </Field>
        {folders.data && (
          <Field label="位置">
            <select name="folder" defaultValue={doc.folderId ?? ""}>
              <FolderOptions folders={folders.data} current={doc.folderId} />
            </select>
          </Field>
        )}
        {types.data && (
          <Field label="文件類型" hint="選了類型的文件要經過簽核才會生效，生效前只有編輯者看得到。">
            <select name="type" defaultValue={doc.type?.id ?? ""}>
              <option value="">一般文件，不需要簽核</option>
              {types.data
                .filter((t) => t.active || t.id === doc.type?.id)
                .map((t) => (
                  <option key={t.id} value={t.id}>
                    {t.name}
                  </option>
                ))}
            </select>
          </Field>
        )}
        <PersonPicker label="責任人" value={responsible} onChange={setResponsible} peopleOnly />
        <Problem error={error} />
        <button className="primary" disabled={busy || !responsible}>
          儲存
        </button>
      </form>
    </Dialog>
  );
}

/** For the uploader of a file that the rules may have blocked by mistake. */
const Appeal = ({ version, open }: { version: Version; open: () => void }) =>
  version.appealUntil && (
    <span>
      {" "}
      這是誤擋嗎？檔案保留到 {when(version.appealUntil)}。{" "}
      <button type="button" onClick={open}>
        <Icon of={ShieldCheck} />
        申請查核
      </button>
    </span>
  );

function AppealDialog({ version, onClose }: { version: Version; onClose: () => void }) {
  const { busy, error, run } = useAction();
  return (
    <Dialog title="申請查核" onClose={onClose}>
      <form
        className="stack"
        onSubmit={(e) => {
          e.preventDefault();
          const note = text(new FormData(e.currentTarget), "note");
          void run(async () => {
            await request("POST", `/api/versions/${version.id}/appeal`, { note });
            announce();
            onClose();
          });
        }}
      >
        <p>資安人員看不到檔案內容，會依你的說明決定。放行後分級為 L4 機密，沒有線上預覽。每個檔案只能申請一次。</p>
        {version.reason === "secret" && <p className="notice">如果檔案裡是真的密碼或金鑰，請不要申請。請先更換憑證，移除後再上傳新版。</p>}
        <Field label="為什麼這是誤擋" hint="例如：手冊裡的範例密碼，不能登入任何系統。請不要在這裡寫出密碼。">
          <textarea name="note" required maxLength={500} rows={3} />
        </Field>
        <Problem error={error} />
        <button className="primary" disabled={busy}>
          送出申請
        </button>
      </form>
    </Dialog>
  );
}

/** What the page says while there is nothing to read. */
function Blank({ version, children }: { version: Version; children?: ReactNode }) {
  const [title, note] = {
    Checking: ["正在檢測這個檔案", "通過後會自動開放。你可以離開這一頁，不影響檢測。"],
    NeedsReview: ["等待人工查核", reasonText(version.reason)],
    Blocked: ["這個檔案沒有開放", reasonText(version.reason)],
    Available: version.preview === "Rendering" ? ["正在產生預覽", "完成後會自動顯示。"] : ["這個版本沒有預覽", version.previewNotice ?? ""],
  }[version.safety] as [string, string];
  return (
    <div className="blank">
      <Rings tones="jajg" className="pale" />
      <span className={`seal ${version.safety}`}>
        <SafetyIcon safety={version.preview === "Rendering" ? "Checking" : version.safety} />
      </span>
      <h2>{title}</h2>
      <p>{note}</p>
      {version.reviewNote && version.safety === "Blocked" && <p>查核說明：{version.reviewNote}</p>}
      {children}
    </div>
  );
}

export function Preview({ version, start = 1, children }: { version: Version; start?: number; children?: ReactNode }) {
  const [number, setNumber] = useState(Math.min(Math.max(1, Math.trunc(start) || 1), version.previewPages || 1));
  const ready = version.safety === "Available" && version.previewPages > 0;
  const { data: page, error } = useData<S<"PageView">>(ready ? `/api/versions/${version.id}/pages/${number}` : null);
  const stage = useRef<HTMLDivElement>(null);
  const turn = (by: number) => {
    setNumber(number + by);
    stage.current?.scrollTo(0, 0);
  };
  if (!ready) return <Blank version={version}>{children}</Blank>;
  return (
    <>
      <div className="stage" ref={stage} tabIndex={0} role="region" aria-label={`第 ${number} 頁內容`}>
        {page ? (
          <div className={`paper ${page.rows ? "grid" : ""}`}>
            {page.notice && <p className="notice">{page.notice}</p>}
            {page.image ? <img src={page.image} alt={page.text || `第 ${number} 頁`} /> : page.rows ? <Sheet rows={page.rows} /> : <pre>{page.text}</pre>}
            <Watermark text={page.watermark} />
          </div>
        ) : (
          <Loading error={error} />
        )}
      </div>
      {version.previewNotice && <p className="quiet">{version.previewNotice}</p>}
      <Pager number={number} pages={version.previewPages} turn={turn} />
    </>
  );
}

export function Pager({ number, pages, turn }: { number: number; pages: number; turn: (by: number) => void }) {
  return (
    <div className="pager">
      <button type="button" aria-label="上一頁" disabled={number <= 1} onClick={() => turn(-1)}>
        <Icon of={ChevronLeft} />
        <span>上一頁</span>
      </button>
      <span role="status">
        第 {number} 頁，共 {pages} 頁
      </span>
      <button type="button" aria-label="下一頁" disabled={number >= pages} onClick={() => turn(1)}>
        <span>下一頁</span>
        <Icon of={ChevronRight} />
      </button>
    </div>
  );
}

function Sheet({ rows }: { rows: string[][] }) {
  return (
    <table className="sheet">
      <tbody>
        {rows.map((row, i) => (
          <tr key={i}>
            {row.map((cell, j) => (
              <td key={j}>{cell}</td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

const Watermark = ({ text }: { text: string }) => (
  <div className="watermark" aria-hidden="true">
    {Array.from({ length: 90 }, (_, i) => (
      <span key={i}>{text}</span>
    ))}
  </div>
);

type Tab = "版本" | "討論" | "簽核" | "分享" | "紀錄";
function Side({
  doc,
  version,
  about,
  choose,
  save,
  mine,
  talk,
}: {
  doc: Doc;
  version: Version;
  about: { data?: Case; error?: Refusal };
  choose: (id: string) => void;
  save?: (v: Version) => void;
  mine: boolean;
  /** Opened from a notice about the discussion. */
  talk: boolean;
}) {
  const tabs: Tab[] = doc.type ? ["版本", "討論", "簽核", "分享", "紀錄"] : ["版本", "討論", "分享", "紀錄"];
  const [picked, setTab] = useState<Tab>(talk ? "討論" : "版本");
  /** Stays in the page from then on, so that nobody loses a comment by looking something up. */
  const [talked, setTalked] = useState(talk);
  const tab = tabs.includes(picked) ? picked : "版本";
  const show = (next: Tab) => {
    setTab(next);
    if (next === "討論") setTalked(true);
  };
  const stage = (v: Version) => (v.stage === "InReview" && v === version && about.data?.state === "Signing" ? "Sealing" : v.stage);
  const move = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = { ArrowRight: 1, ArrowLeft: -1 }[e.key];
    if (!step) return;
    const next = (tabs.indexOf(tab) + step + tabs.length) % tabs.length;
    show(tabs[next]!);
    (e.currentTarget.children[next] as HTMLElement).focus();
  };
  return (
    <aside aria-label="文件資訊">
      <dl>
        {doc.type && (
          <>
            <dt>類型</dt>
            <dd>{doc.type.name}</dd>
            <dt>狀態</dt>
            <dd>
              <StageMark stage={stage(version)} />
            </dd>
          </>
        )}
        <dt>分級</dt>
        <dd>{version.level ? <LevelMark level={version.level} /> : version.safety === "Checking" ? "檢測後決定" : "未定"}</dd>
        <dt>責任人</dt>
        <dd>{doc.responsible.name}</dd>
        <dt>更新</dt>
        <dd>{when(doc.updatedAt)}</dd>
        {doc.nextReviewOn && (
          <>
            <dt>下次複審</dt>
            <dd>{day(doc.nextReviewOn)}</dd>
          </>
        )}
        {doc.retainUntil && (
          <>
            <dt>保存到</dt>
            <dd>{day(doc.retainUntil)}</dd>
          </>
        )}
      </dl>
      <div role="tablist" aria-label="文件資訊分頁" onKeyDown={move}>
        {tabs.map((t) => (
          <button key={t} type="button" role="tab" id={`tab-${t}`} aria-selected={t === tab} aria-controls="side-panel" tabIndex={t === tab ? 0 : -1} onClick={() => show(t)}>
            {t}
          </button>
        ))}
      </div>
      <div role="tabpanel" id="side-panel" aria-labelledby={`tab-${tab}`}>
        {talked && (
          <div hidden={tab !== "討論"}>
            <Discussion documentId={doc.id} versionId={version.safety === "Available" ? version.id : doc.versions.find((v) => v.number === doc.currentVersion)?.id} />
          </div>
        )}
        {tab === "版本" ? (
          <ol className="versions">
            {doc.versions.map((v) => (
              <li key={v.id} className={v === version ? "shown" : undefined}>
                <div>
                  <strong>v{v.number}</strong> {doc.type ? <StageMark stage={stage(v)} /> : <LevelMark level={v.level} />} {v.safety !== "Available" && <SafetyMark safety={v.safety} />}
                  {doc.type ? v === version && <span className="now">顯示中</span> : v.number === doc.currentVersion && <span className="now">目前版本</span>}
                </div>
                <small>
                  {v.editors.length ? `${v.editors.join("、")}線上編輯` : v.uploadedBy}，{when(v.createdAt)}，{size(v.size)}
                </small>
                {doc.type && v.stage !== "Approved" && v.effectiveOn && <small>{period(v.effectiveOn, v.retiredOn)}</small>}
                {v !== version && v.safety !== "Available" && v.safety !== "Checking" && <p>{reasonText(v.reason)}</p>}
                {v.reviewNote && (v !== version || v.safety !== "Blocked") && <p>查核說明：{v.reviewNote}</p>}
                <div className="line">
                  {v !== version && (
                    <button type="button" className="plain" aria-label={`查看 v${v.number}`} onClick={() => choose(v.id)}>
                      查看
                    </button>
                  )}
                  {v.safety === "Available" && (v.number !== doc.currentVersion || v.signedAt) && save && (
                    <button type="button" className="plain" aria-label={`下載 v${v.number}`} onClick={() => save(v)}>
                      下載
                    </button>
                  )}
                </div>
              </li>
            ))}
          </ol>
        ) : tab === "討論" ? null : tab === "簽核" ? (
          !version.approvalId ? (
            <p className="quiet">v{version.number} 還沒有送審紀錄，或你沒有查看權限。</p>
          ) : !about.data ? (
            <Loading error={about.error} />
          ) : (
            <>
              <dl>
                <dt>案件</dt>
                <dd>
                  <Link href={`/approvals/${about.data.id}`}>{about.data.number}</Link>
                </dd>
                <dt>送出</dt>
                <dd>
                  {about.data.requester.name}，{when(about.data.createdAt)}
                </dd>
              </dl>
              <Trail steps={stepsOf(about.data)} label="簽核進度" />
            </>
          )
        ) : tab === "分享" ? (
          <>
            <p className="quiet">「{doc.spaceName}」的成員依空間權限存取。這裡列出另外分享的對象，上傳新版後會自動沿用。</p>
            {doc.actions.includes("share") ? (
              <>
                {!doc.actions.includes("shareOutside") && <p className="quiet">你可以分享給看得到這個位置的人，例如讓對方也能編輯；對方離開空間後，分享會自動失效。要給其他部門，請洽空間管理者。</p>}
                <Members path={`/api/documents/${doc.id}/shares`} label="分享給" action="分享" roles={["Viewer", "Editor"]} empty="尚未另外分享。" responsible={mine} />
              </>
            ) : (
              <p>{doc.currentVersion ? "只有可編輯的成員能查看與調整分享。" : "文件通過安全檢測後才能分享。"}</p>
            )}
            {doc.actions.includes("edit") && <ExternalLinks documentId={doc.id} />}
          </>
        ) : doc.actions.includes("edit") ? (
          <Events id={doc.id} />
        ) : (
          <p>只有可編輯的成員能查看紀錄。</p>
        )}
      </div>
    </aside>
  );
}

function Events({ id }: { id: string }) {
  const { data, error } = useData<S<"EventView">[]>(`/api/documents/${id}/events`);
  if (!data) return <Loading error={error} />;
  return (
    <ol className="events">
      {data.map((e) => (
        <li key={e.id}>
          <strong>{actionName(e.action)}</strong>
          {e.result !== "ok" && `：${resultName(e.result)}`}
          {e.versionNumber && ` v${e.versionNumber}`}
          <small>
            {e.actorName ?? "系統"}，{when(e.at)}
          </small>
          {facts(e) && <small>{facts(e)}</small>}
        </li>
      ))}
    </ol>
  );
}
