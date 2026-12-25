import { useState } from "react";
import { Bell, CalendarCheck, Check, ClipboardCheck, MessageCircle, PenLine, ShieldAlert, ShieldCheck, TriangleAlert, Undo2, UserRoundCheck } from "lucide-react";
import { request, type S } from "./api";
import { useChanges } from "./live";
import { KINDS } from "./Trail";
import { Icon, Link, Loading, Modal, useData, when } from "./ui";

type Notice = S<"NoticeView">;
/** What is not about a document leads to where it can be settled. */
const PLACES: Partial<Record<S<"NoticeKind">, string>> = { CaseOpened: "/admin/security", PolicyProposed: "/admin/security/policies", HandedOver: "/files", SignInChanged: "/me", CertificateChanged: "/me", DutiesChanged: "/admin", AccountProposed: "/admin/accounts" };
const TEXT: Record<S<"NoticeKind">, { icon: typeof Bell; tone?: string; says: (name: string) => string }> = {
  YourTurn: { icon: PenLine, says: (n) => `${n} 等你簽核` },
  Overdue: { icon: TriangleAlert, tone: "red", says: (n) => `${n} 已超過期限` },
  Finished: { icon: Check, says: (n) => `${n} 已完成簽核` },
  Returned: { icon: Undo2, says: (n) => `${n} 已退回` },
  Stuck: { icon: TriangleAlert, tone: "red", says: (n) => `${n} 的簽核無法繼續` },
  Expiring: { icon: TriangleAlert, tone: "red", says: () => "公司憑證將在 30 天內到期，請更換" },
  CheckOutEnded: { icon: Undo2, says: (n) => `${n} 已由管理者解除簽出` },
  Mentioned: { icon: MessageCircle, says: (n) => `有人在 ${n} 的討論中提到你` },
  Replied: { icon: MessageCircle, says: (n) => `有人回覆你在 ${n} 的留言` },
  Assigned: { icon: ClipboardCheck, says: (n) => `有人把 ${n} 的事項交辦給你` },
  TaskDue: { icon: TriangleAlert, tone: "red", says: (n) => `你在 ${n} 的交辦事項已到期` },
  TaskDone: { icon: Check, says: (n) => `你在 ${n} 交辦的事項已完成` },
  EditHeld: { icon: TriangleAlert, tone: "red", says: (n) => `${n} 的線上編輯沒有成為新版本，需要修正` },
  EditExpiring: { icon: TriangleAlert, tone: "red", says: (n) => `${n} 保留的編輯內容一天後會移除` },
  ReviewDue: { icon: CalendarCheck, says: (n) => `${n} 快到複審日了，請確認內容是否仍適用` },
  ReviewOverdue: { icon: CalendarCheck, tone: "red", says: (n) => `${n} 已到複審日，請確認續用、改版或廢止` },
  HandoverWaiting: { icon: UserRoundCheck, says: () => "有同仁離職或調職，請指定文件的接手人" },
  HandedOver: { icon: UserRoundCheck, says: () => "有文件交接給你，你現在是責任人" },
  CaseOpened: { icon: ShieldAlert, tone: "red", says: () => "資安中心有新的案件" },
  PolicyProposed: { icon: ShieldCheck, says: () => "有分級規則的修改等待核准" },
  SignInChanged: { icon: ShieldAlert, tone: "red", says: () => "管理員變更了你的密碼、登入方式或電子郵件。不是你要求的話，請立即聯絡資安人員" },
  CertificateChanged: { icon: ShieldAlert, tone: "red", says: () => "管理員變更了你登記的簽章憑證。不是你要求的話，請立即聯絡資安人員" },
  DutiesChanged: { icon: ShieldAlert, says: () => "有職責的帳號被新增、停用，或變更了職責或登入方式，請核對是否正當" },
  AccountProposed: { icon: ShieldCheck, says: () => "有帳號的職責或登入方式變更等待核准" },
  EditGivenUp: { icon: Undo2, says: (n) => `${n} 保留的編輯內容已被放棄` },
};

/** The bell, and what it has to say. */
export function Notices() {
  const { data, error, reload } = useData<S<"NoticesView">>("/api/notices");
  useChanges(reload);
  const [open, setOpen] = useState(false);
  const read = (ids?: string[]) => void request("POST", "/api/notices/read", { ids: ids ?? null }).then(reload, () => {});
  const close = () => setOpen(false);
  const unread = data?.unread ?? 0;
  return (
    <>
      <button type="button" className="plain icon bell" aria-label={unread ? `通知，${unread} 則未讀` : "通知"} onClick={() => setOpen(true)}>
        <Icon of={Bell} />
        {unread > 0 && <span className="spot" />}
      </button>
      {open && (
        <Modal label="通知" className="notices" onClose={close} light>
          <header>
            <h2>通知</h2>
            <button type="button" className="plain" disabled={!unread} onClick={() => read()}>
              全部標為已讀
            </button>
          </header>
          {!data ? (
            <Loading error={error} />
          ) : data.items.length ? (
            <ul>
              {data.items.map((n) => (
                <Item
                  key={n.id}
                  notice={n}
                  onOpen={() => {
                    if (!n.read) read([n.id]);
                    close();
                  }}
                />
              ))}
            </ul>
          ) : (
            <p className="quiet">目前沒有通知。輪到你簽核，或你送出的案件有結果時，會出現在這裡。</p>
          )}
          <footer onClick={close}>
            <Link className="button plain" href="/me">
              郵件與代理設定
            </Link>
          </footer>
        </Modal>
      )}
    </>
  );
}

function Item({ notice: n, onOpen }: { notice: Notice; onOpen: () => void }) {
  const { icon, tone, says } = TEXT[n.kind];
  const talk = ["Mentioned", "Replied", "Assigned", "TaskDue", "TaskDone"].includes(n.kind) ? "?talk=1" : "";
  const href = n.approvalId ? `/approvals/${n.approvalId}` : n.documentId ? `/documents/${n.documentId}${talk}` : (PLACES[n.kind] ?? "/");
  return (
    <li className={n.read ? undefined : "new"} onClick={onOpen}>
      <Link href={href}>
        <span className={tone}>
          <Icon of={icon} />
        </span>
        <span>
          {n.read ? says(n.documentName ?? "文件") : <strong>{says(n.documentName ?? "文件")}</strong>}
          {n.about && (
            <small>
              {KINDS[n.about].name}，{n.number}
            </small>
          )}
        </span>
        <time dateTime={n.at}>{when(n.at, true)}</time>
      </Link>
    </li>
  );
}
