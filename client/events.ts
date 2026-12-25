import type { S } from "./api";
import { levelName, ROLES, size } from "./ui";

const ACTIONS: Record<string, string> = {
  "version.upload": "上傳版本",
  "version.inspect": "安全檢測",
  "version.release": "開放版本",
  "version.view": "查看預覽",
  "version.clear": "人工查核",
  "download.start": "開始下載",
  "download.end": "結束下載",
  "document.update": "修改文件資料",
  "document.delete": "移到回收桶",
  "document.restore": "還原文件",
  "document.lower": "調降分級",
  "publish.effective": "版本生效",
  "publish.retire": "版本失效",
  "approval.submit": "送出申請",
  "approval.page": "查看定稿",
  "approval.diff": "查看差異",
  "approval.approve": "核准",
  "approval.return": "退回案件",
  "approval.withdraw": "撤回案件",
  "approval.transfer": "轉派案件",
  "approval.add": "加簽",
  "approval.reassign": "改派案件",
  "approval.sign": "公司簽章",
  "approval.refuse": "平台退回案件",
  "approval.fail": "案件無法繼續",
  "approval.retry": "重試案件",
  "approval.void": "內容與送審時不符",
  "link.create": "建立對外連結",
  "link.address": "取得連結網址",
  "link.revoke": "撤銷對外連結",
  "external.start": "外部收件人開始下載",
  "external.end": "外部收件人結束下載",
  "delegation.set": "設定代理人",
  "type.set": "設定文件類型",
  "route.set": "設定簽核流程",
  "session.confirm": "再次確認身分",
  "share.set": "分享",
  "share.suspend": "暫停分享",
  "share.resume": "恢復分享",
  "grant.set": "設定權限",
  "grant.remove": "移除權限",
  "space.create": "建立空間",
  "folder.create": "新增資料夾",
  "folder.update": "修改資料夾",
  "person.create": "建立帳號",
  "person.update": "修改帳號",
  "person.positions": "調整職務",
  "person.secret": "變更密碼",
  "session.start": "登入",
  "session.end": "登出",
  "department.create": "建立部門",
  "department.update": "修改部門",
};
const RESULTS: Record<string, string> = {
  ok: "完成",
  blocked: "已攔截",
  opaque: "無法自動讀取",
  failed: "未完成",
  rejected: "未放行",
  refused: "已拒絕",
  interrupted: "中途停止",
  integrity: "內容與紀錄不符",
};
export const actionName = (action: string) => ACTIONS[action] ?? action;
export const resultName = (result: string) => RESULTS[result] ?? result;

/** The few facts worth reading at a glance. The complete record stays in the database. */
export function facts(e: S<"EventView">) {
  const d = (e.detail ?? {}) as Record<string, unknown>;
  return [
    typeof d.page === "number" && `第 ${d.page} 頁`,
    typeof d.purpose === "string" && `用途：${d.purpose}`,
    typeof d.note === "string" && `說明：${d.note}`,
    typeof d.reason === "string" && `原因：${d.reason}`,
    typeof d.recipient === "string" && `收件人：${d.recipient}`,
    typeof d.bytes === "number" && size(d.bytes),
    typeof d.level === "string" && levelName(d.level as S<"Level">),
    typeof d.role === "string" && `可${ROLES[d.role as S<"SpaceRole">]}`,
  ]
    .filter(Boolean)
    .join("，");
}
