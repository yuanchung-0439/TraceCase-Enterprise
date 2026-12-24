namespace TraceCase.Core.Approvals;

/// <summary>Cases keep a code, or a sentence written by the engine. People always read a sentence.</summary>
public static class ApprovalProblem
{
    public static string? Text(ApprovalState state, string? problem) => problem switch
    {
        null => null,
        _ when state == ApprovalState.Returned => problem, // The words of the signer who declined.
        "dependency_unavailable" => "平台暫時連不上需要的服務。",
        "check_failed" => "簽章沒有通過驗證。",
        "approved_changed" or "prepared_changed" or "integrity" => "檔案內容和核准時不一致。",
        "signer_left" => "下一位簽章人的帳號已停用。請結束案件，再由申請人改選簽章人後重新送審。",
        "certificate_expired" => "公司憑證不在有效期間內。",
        "timestamp_refused" => "時間戳服務拒絕了要求，或回覆無法使用。",
        "signature_too_large" => "公司憑證太大，放不進簽章欄位。",
        "legal_hold" => "文件在法務保留中，沒有刪除任何檔案。解除保留後可以重試。",
        "still_in_use" or "too_early" or "no_retention" => "文件目前不符合銷毀條件，沒有刪除任何檔案。",
        _ when problem.Any(c => c > 127) => problem,
        _ => "處理時發生錯誤。",
    };
}
