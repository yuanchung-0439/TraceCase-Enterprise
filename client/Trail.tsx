import { Fragment, type ReactNode } from "react";
import { BadgeCheck, Calendar, Clock3, Download, FileCheck, History, Link2, type LucideIcon, Pencil, ShieldCheck, Stamp, Trash2, TriangleAlert } from "lucide-react";
import type { S } from "./api";
import { day, Icon, when } from "./ui";

export type Case = S<"ApprovalView">;

/** A step is a jade disc: finished has a check, the current one is apricot, the company's seal is gold. */
type Bead = "done" | "now" | "wait" | "back" | "gold" | "sealed";
const Disc = ({ state }: { state: Bead }) => (
  <svg className={`bead ${state}`} viewBox="0 0 30 30" aria-hidden="true">
    <circle cx="15" cy="15" r="12.4" />
    {state === "done" && <path d="M10.6 15.4l3 3 6-6.4" />}
    {state === "back" && <path d="M11.5 11.5l7 7m0-7l-7 7" />}
    {state === "sealed" && <circle className="heart" cx="15" cy="15" r="3.6" />}
  </svg>
);

export interface Step {
  state: Bead;
  name: string;
  lines: { who: string; note?: string; comment?: string | null }[];
}

export const Trail = ({ steps, label }: { steps: Step[]; label: string }) => (
  <ol className="trail" aria-label={label}>
    {steps.map((s, i) => (
      <li key={i} className={s.state === "done" || s.state === "now" ? s.state : undefined}>
        <Disc state={s.state} />
        <div>
          <strong>{s.name}</strong>
          {s.lines.map((l, n) => (
            <Fragment key={n}>
              <span>{l.who}</span>
              {l.note && <small>{l.note}</small>}
              {l.comment && <p>{l.comment}</p>}
            </Fragment>
          ))}
        </div>
      </li>
    ))}
  </ol>
);

/** The same discs in one line, for lists. */
export const Chain = ({ steps }: { steps: { state: Bead; name: string }[] }) => (
  <ol className="chain">
    {steps.map((s, i) => (
      <li key={i}>
        <Disc state={s.state} />
        {s.name}
      </li>
    ))}
  </ol>
);
export const SEAL = "公司簽章";
export const OWN = "個人簽署";
const SIGNING: Record<S<"SignerState">, string> = { Signed: "", Checking: "正在檢查簽章", Turn: "輪到簽署", Later: "用自己的憑證，依順序簽" };

/** Overdue, today or later. */
export const isLate = (at: string) => new Date(at) < new Date();
export const due = (at: string) => (isLate(at) ? `${when(at, true).split(" ")[0]}到期` : `${when(at)} 到期`);

const VERDICTS: Record<S<"Verdict">, string> = { Approved: "核准", Returned: "退回", Transferred: "轉派" };

/** The route of a case that was sent. */
export function stepsOf(a: Case): Step[] {
  const all = a.state === "Signing" || a.state === "Done" || (a.state === "Failed" && a.rendition !== null && a.currentStep === a.steps.length);
  // A signer who declines ends the case after every step was approved.
  const last = a.steps.at(-1)?.seats.filter((x) => !x.replaced) ?? [];
  const declined = a.state === "Returned" && a.signers.length > 0 && a.currentStep === a.steps.length && (a.steps.at(-1)!.mode === "Any" ? last.some((x) => x.approved) : last.every((x) => x.approved));
  const steps = a.steps.map((s): Step => {
    const seats = s.seats.filter((x) => !x.replaced);
    const passed = all || declined || s.order < a.currentStep;
    const now = a.state === "Open" && s.order === a.currentStep;
    const past = s.seats
      .flatMap((x) => x.decisions.filter((d) => d.counts || d.verdict !== "Approved"))
      .sort((x, y) => x.at.localeCompare(y.at))
      .map((d) => ({ who: d.onBehalfOf ? `${d.person.name}（代理${d.onBehalfOf.name}）` : d.person.name, note: `${when(d.at)} ${VERDICTS[d.verdict]}`, comment: d.comment }));
    const left = passed ? [] : seats.filter((x) => !x.approved);
    const either = s.mode === "Any" && left.length > 1 && !left.some((x) => x.addedBy);
    const note = now ? `${a.actions.includes("approve") ? "輪到你" : "等待中"}${a.dueAt ? `，${due(a.dueAt)}` : ""}` : either ? "任一人核准即可" : undefined;
    const ended = a.state === "Returned" || a.state === "Withdrawn";
    return {
      state: passed ? "done" : now ? "now" : a.state === "Returned" && s.order === a.currentStep ? "back" : "wait",
      name: s.name,
      lines: [...past, ...(left.length && !(ended && past.length) ? [{ who: left.map((x) => x.person.name).join(either ? "或" : "、"), note }] : [])],
    };
  });
  if (a.kind === "Destroy")
    return [
      ...steps,
      {
        state: a.state === "Done" ? "done" : a.state === "Signing" ? "now" : a.state === "Failed" && all ? "back" : "wait",
        name: "銷毀",
        lines: [{ who: "平台自動執行", note: a.state === "Done" ? `${when(a.closedAt!)} 完成` : "完成後產生銷毀證明" }],
      },
    ];
  if (a.signers.length) {
    const left = a.signers.some((s) => s.state !== "Signed");
    return [
      ...steps,
      {
        state: !left ? "done" : a.state === "Signing" ? "now" : declined ? "back" : "wait",
        name: OWN,
        lines: a.signers.map((s) => ({ who: s.person.name, note: s.state === "Signed" ? `${when(s.signedAt!)}，${s.timeStamped ? "附時間戳記" : "平台收到的時間"}` : SIGNING[s.state] })),
      },
    ];
  }
  if (!a.companySignature) return steps;
  const signed = a.rendition?.signedAt;
  return [
    ...steps,
    signed
      ? { state: "sealed", name: SEAL, lines: [{ who: "公司數位簽章", note: `${when(signed)} 蓋章，已驗證` }] }
      : { state: a.state === "Signing" ? "now" : a.state === "Failed" && all ? "back" : "gold", name: SEAL, lines: [{ who: "平台自動蓋章", note: a.state === "Signing" ? "處理中，未完成時會自動重試" : "全部核准後" }] },
  ];
}

export const KINDS: Record<S<"InboxKind">, { name: string; icon: LucideIcon }> = {
  Publish: { name: "發布", icon: FileCheck },
  Download: { name: "下載", icon: Download },
  LowerLevel: { name: "調降分級", icon: ShieldCheck },
  External: { name: "對外分享", icon: Link2 },
  Destroy: { name: "銷毀", icon: Trash2 },
  Inspection: { name: "人工查核", icon: TriangleAlert },
};
export const KindMark = ({ kind }: { kind: S<"InboxKind"> }) => (
  <span className="kind">
    <Icon of={KINDS[kind].icon} />
    {KINDS[kind].name}
  </span>
);

type Stage = S<"Stage"> | "Sealing";
const STAGES: Record<Stage, { name: string; icon: LucideIcon }> = {
  Draft: { name: "草稿", icon: Pencil },
  InReview: { name: "審核中", icon: Clock3 },
  Sealing: { name: "待簽章", icon: Stamp },
  Approved: { name: "已核准", icon: Calendar },
  Effective: { name: "生效中", icon: BadgeCheck },
  Retired: { name: "已失效", icon: History },
};
export const StageMark = ({ stage }: { stage: Stage }) => (
  <span className={`phase ${stage}`}>
    <Icon of={STAGES[stage].icon} />
    {STAGES[stage].name}
  </span>
);

/** One line above the document: what is going on, and at most one way to act on it. */
export const Strip = ({ icon, tone = "", children, action }: { icon: LucideIcon; tone?: "" | "gold" | "red"; children: ReactNode; action?: ReactNode }) => (
  <div className={`strip ${tone}`}>
    <Icon of={icon} />
    <p>{children}</p>
    {action}
  </div>
);

export const period = (from: string | null, to: string | null) => (from && to ? from > to ? "未曾生效" : `${day(from)} 至 ${day(to)}` : from ? `自 ${day(from)} 起` : "");
