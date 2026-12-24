import { useState } from "react";
import { CalendarClock, CloudOff, Download, LoaderCircle, Lock, LockOpen, SquarePen, TriangleAlert, Undo2, Upload } from "lucide-react";
import { request, type S } from "./api";
import { Strip } from "./Trail";
import { Avatar, Dialog, Icon, Link, Problem, useAction, when } from "./ui";

type Doc = S<"DocumentView">;
/** How long a document stays with one person. Editing:CheckOutHours on the server decides, the strip shows the real time. */
const HOURS = 8;

const joined = (names: string[]) => (names.length < 2 ? names.join("") : `${names.slice(0, -1).join("、")}和${names.at(-1)}`);
/** The names of others as they are, this person as "you" and first. */
const asYou = (names: string[], me: string) => (names.includes(me) ? ["你", ...names.filter((n) => n !== me)] : names);

const HELD: Record<string, string> = {
  secret: "因為裡面含有密碼或金鑰。",
  restricted: "因為裡面含有公司限制的字詞。",
  rejected: "因為資安人員查核後未放行。",
  unreadable: "因為內容無法辨識。",
};

/** What stands between this person and changing the document, for those who may change it at all. */
export function situation(doc: Doc, me: S<"MeView">) {
  const { checkOut, editing } = doc;
  const newest = doc.versions[0]!;
  const live = editing?.state === "Open";
  return {
    /** Someone else has it, or work in the online editor is not a version yet. */
    blocked: !!editing || (!!checkOut && !checkOut.mine),
    /** Going on in the online editor is possible, alone or with others. */
    joins: live,
    inside: live && editing.editors.some((e) => e.id === me.id),
    fromEditor: newest.safety === "Checking" && newest.editors.length > 0,
    pending: doc.pending,
  };
}

export function EditStrip({ doc, me, down, reload, onCheckOut, manages }: { doc: Doc; me: S<"MeView">; down: boolean; reload: () => void; onCheckOut?: () => void; manages: boolean }) {
  const [dialog, setDialog] = useState<"release" | "giveUp">();
  const { error, run } = useAction();
  const { checkOut, editing } = doc;
  const newest = doc.versions[0]!;
  const seen = doc.currentVersion;
  const close = () => setDialog(undefined);
  const giveBack = () => run(() => request("DELETE", `/api/documents/${doc.id}/checkout`).then(reload));

  const strips = [];
  if (down)
    strips.push(
      <Strip key="down" icon={CloudOff} tone="gold">
        <strong>線上編輯暫時無法使用。</strong>已儲存的內容都還在。{onCheckOut && "急著修改時，可以簽出後用自己的電腦編輯。"}
      </Strip>,
    );
  if (editing?.state === "Open") {
    const people = asYou(editing.editors.map((e) => e.name), me.name);
    strips.push(
      people.length ? (
        <Strip key="open" icon={SquarePen} action={<span className="faces">{editing.editors.map((e) => <Avatar key={e.id} name={e.name} />)}</span>}>
          <strong>{joined(people)}正在線上編輯。</strong>你看到的是 v{seen}。全部編輯完成後才能上傳新版或簽出。
        </Strip>
      ) : (
        <Strip key="open" icon={LoaderCircle}>
          <strong>剛才的修改正在存成新版本，約需半分鐘。</strong>在那之前不能上傳新版或簽出。
        </Strip>
      ),
    );
  } else if (editing?.state === "Held") {
    const until = editing.keptUntil && when(editing.keptUntil, true).split(" ")[0];
    strips.push(
      editing.mine ? (
        <Strip
          key="held"
          icon={TriangleAlert}
          tone="red"
          action={
            <>
              <button type="button" onClick={() => setDialog("giveUp")}>
                放棄修改
              </button>
              <Link className="button danger" href={`/documents/${doc.id}/edit`}>
                <Icon of={SquarePen} />
                開啟並修正
              </Link>
            </>
          }
        >
          {editing.reason ? (
            <>
              <strong>這次的修改沒有成為新版本，{HELD[editing.reason] ?? "因為沒有通過安全檢測。"}</strong>內容保留到 {until}，修正後就能通過。原因只有參與編輯的人和責任人看得到。
            </>
          ) : (
            <>
              <strong>最後一次儲存的修改沒有趕上新版本。</strong>內容保留到 {until}。開啟後按「完成編輯」，就會成為新版本。
            </>
          )}
        </Strip>
      ) : (
        <Strip
          key="held"
          icon={Lock}
          tone="gold"
          action={
            manages && (
              <button type="button" onClick={() => setDialog("giveUp")}>
                放棄那次修改
              </button>
            )
          }
        >
          <strong>有一次線上編輯還沒完成。</strong>參與編輯的人要在 {until} 前修正。在那之前不能上傳新版、簽出或線上編輯。
        </Strip>
      ),
    );
  } else if (newest.safety === "Checking" && newest.editors.length)
    strips.push(
      <Strip key="checking" icon={LoaderCircle}>
        <strong>{joined(asYou(newest.editors, me.name))}的修改正在檢測。</strong>通過後會成為 v{newest.number}，在那之前其他成員看到的是 v{seen}。
      </Strip>,
    );
  else if (doc.pending && newest.safety !== "Checking" && newest.safety !== "NeedsReview")
    // A colleague's, which nobody else sees before it has passed.
    strips.push(
      <Strip key="pending" icon={LoaderCircle}>
        <strong>有一個較新的版本正在檢測或等待查核。</strong>在那之前不能上傳新版、簽出或線上編輯。
      </Strip>,
    );
  if (checkOut)
    strips.push(
      checkOut.mine ? (
        <Strip
          key="mine"
          icon={Lock}
          action={
            <button type="button" onClick={() => void giveBack()}>
              <Icon of={LockOpen} />
              不改了，直接歸還
            </button>
          }
        >
          <strong>你已簽出這份文件，{when(checkOut.until)} 自動歸還。</strong>改好後上傳新版，就會一併歸還。
        </Strip>
      ) : (
        <Strip
          key="other"
          icon={Lock}
          tone="gold"
          action={
            manages && (
              <button type="button" onClick={() => setDialog("release")}>
                <Icon of={LockOpen} />
                解除簽出
              </button>
            )
          }
        >
          <strong>
            {checkOut.person.name}已簽出這份文件，最晚{when(checkOut.until)} 歸還。
          </strong>
          在那之前不能上傳新版或線上編輯。
        </Strip>
      ),
    );
  return (
    <>
      {strips}
      {!dialog && <Problem error={error} />}
      {dialog === "release" && checkOut && (
        <Dialog title={`解除${checkOut.person.name}的簽出`} onClose={close}>
          <p>解除後，其他人就能修改這份文件。{checkOut.person.name}會收到通知。</p>
          <p className="notice">{checkOut.person.name}電腦上還沒上傳的修改不會自動合併。建議先問問看是否快完成了。</p>
          <div className="line">
            <button type="button" className="danger" onClick={() => void giveBack().then((ok) => ok && close())}>
              <Icon of={LockOpen} />
              解除簽出
            </button>
            <button type="button" onClick={close}>
              取消
            </button>
          </div>
          <Problem error={error} />
        </Dialog>
      )}
      {dialog === "giveUp" && (
        <Dialog title="放棄這次修改" onClose={close}>
          <p>保留的內容會立即刪除，無法復原。文件維持 v{seen}，其他人可以重新開始修改。</p>
          <div className="line">
            <button type="button" className="danger" onClick={() => void run(() => request("DELETE", `/api/documents/${doc.id}/edit`).then(reload)).then((ok) => ok && close())}>
              <Icon of={Undo2} />
              放棄修改
            </button>
            <button type="button" onClick={close}>
              取消
            </button>
          </div>
          <Problem error={error} />
        </Dialog>
      )}
    </>
  );
}

/** Takes the document for one person. Downloading follows the same rules as always. */
export function CheckOutDialog({ doc, onClose, onDone }: { doc: Doc; onClose: () => void; onDone: () => void }) {
  const { busy, error, run } = useAction();
  const asks = doc.downloadRule === "Approval";
  return (
    <Dialog title={`簽出「${doc.name}」`} onClose={onClose}>
      <p>
        {asks ? "簽出後，接著申請下載這份機密文件。" : "簽出後，檔案會下載到你的電腦。"}其他人在你歸還前不能修改，但仍然看得到 v{doc.currentVersion}。
      </p>
      <ul className="terms">
        <li>
          <Icon of={CalendarClock} />
          最晚{when(new Date(Date.now() + HOURS * 3_600_000).toISOString())} 自動歸還，共 {HOURS} 小時
        </li>
        <li>
          <Icon of={Upload} />
          上傳新版後會自動歸還
        </li>
      </ul>
      <div className="line">
        <button type="button" className="primary" disabled={busy} onClick={() => void run(() => request("POST", `/api/documents/${doc.id}/checkout`)).then((ok) => ok && onDone())}>
          <Icon of={Download} />
          {asks ? "簽出" : "簽出並下載"}
        </button>
        <button type="button" onClick={onClose}>
          取消
        </button>
      </div>
      <Problem error={error} />
    </Dialog>
  );
}
