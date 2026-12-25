import { useState } from "react";
import { Check, ShieldCheck } from "lucide-react";
import { type Refusal, request, type S } from "./api";
import { announce } from "./live";
import type { Case } from "./Trail";
import { Dialog, Field, Icon, Problem, useAction } from "./ui";

// A little less than the five minutes that the server allows.
const FRESH = 4.5 * 60_000;
let confirmedAt = -FRESH;

const draft = (me: string, id: string) => `confirming:${me}:${id}`;
/** What the signer had written before going to the company's sign-in page. Can be read once. */
export function returned(me: string, id: string) {
  const comment = sessionStorage.getItem(draft(me, id));
  sessionStorage.removeItem(draft(me, id));
  return comment ?? undefined;
}

/** Approving always asks who is there. Within five minutes, the next case does not ask again. */
export function Confirm({ me, about, comment: written, onClose, onDone }: { me: S<"MeView">; about: Case; comment?: string; onClose: () => void; onDone: () => void }) {
  const failed = written !== undefined && new URLSearchParams(location.search).get("confirm") === "failed";
  const { busy, error, run } = useAction();
  const [comment, setComment] = useState(written ?? "");
  const [password, setPassword] = useState("");
  const [asks, setAsks] = useState(me.external ? written === undefined || failed : performance.now() - confirmedAt > FRESH);
  const next = about.steps.find((s) => s.order === about.currentStep + 1);
  const destroys = about.kind === "Destroy";
  const approve = async () => {
    if (asks) {
      await request("POST", "/api/auth/confirm", { password });
      confirmedAt = performance.now();
      setAsks(false);
    }
    try {
      await request("POST", `/api/approvals/${about.id}/approve`, { comment: comment || null });
    } catch (e) {
      if ((e as Refusal).code === "confirm_required") {
        confirmedAt = -FRESH;
        setAsks(true);
      }
      throw e;
    }
    announce();
    onDone();
  };
  return (
    <Dialog title={`${destroys ? "同意銷毀" : "核准"}「${about.documentName}」`} onClose={onClose}>
      <form
        className="stack"
        onSubmit={(e) => {
          e.preventDefault();
          void run(approve);
        }}
      >
        <p>
          {next ? `這一關核准後會送到「${next.name}」。` : destroys ? "這是最後一關，核准後平台會永久刪除所有版本，並留下銷毀證明。" : about.signers.length ? `這是最後一關，核准後由${about.signers.map((s) => s.person.name).join("、")}依序簽署。` : about.companySignature ? "這是最後一關，核准後平台會蓋上公司簽章。" : "這是最後一關，核准後就會完成。"}
          送出後不能收回。
        </p>
        <Field label="意見（可不填）">
          <textarea rows={2} maxLength={1000} value={comment} onChange={(e) => setComment(e.target.value)} />
        </Field>
        {asks && !me.external && (
          <Field label="輸入密碼，確認是你本人" hint="5 分鐘內再核准其他案件，不用重新輸入。">
            <input type="password" autoComplete="current-password" required value={password} onChange={(e) => setPassword(e.target.value)} />
          </Field>
        )}
        {failed && !error && (
          <p className="problem" role="alert">
            沒有完成身分確認，請再試一次。
          </p>
        )}
        <Problem error={error} />
        <div className="line">
          {asks && me.external ? (
            <button
              type="button"
              className="primary"
              onClick={() => {
                sessionStorage.setItem(draft(me.id, about.id), comment);
                location.assign(`/api/auth/external/confirm?to=/approvals/${about.id}`);
              }}
            >
              <Icon of={ShieldCheck} />
              用公司帳號確認身分
            </button>
          ) : (
            <button className={destroys ? "danger" : "primary"} disabled={busy}>
              <Icon of={Check} />
              {destroys ? "確認銷毀" : "確認核准"}
            </button>
          )}
          <button type="button" onClick={onClose}>
            取消
          </button>
        </div>
      </form>
    </Dialog>
  );
}
