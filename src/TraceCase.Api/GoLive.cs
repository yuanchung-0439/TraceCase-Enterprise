using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Directory;
using TraceCase.Core.Jobs;
using TraceCase.Core.Signing;
using TraceCase.Core.Storage;

namespace TraceCase.Api;

/// <summary>Names every setting that is fine for trying the platform out and not for real documents. docs/go-live.md explains each one.</summary>
public sealed class GoLive(TraceDb db, IConfiguration settings, SignatureKeys keys, Policy policy, TimeProvider clock)
{
    /// <summary>Worth doing, but the storage that comes with the platform has only one account.</summary>
    public IReadOnlyList<string> Remarks()
    {
        var accounts = Enum.GetNames<Zone>().Select(z => $"Zones:{z}").Append("Audit").Select(place => settings[$"Storage:{place}:AccessKey"] ?? settings["Storage:AccessKey"]).ToList();
        return accounts.Distinct().Count() == accounts.Count ? [] : ["各分級共用同一個儲存帳號。改用公司的物件儲存時，請為每個儲存區設定自己的帳號，外洩時才不會波及全部檔案。"];
    }

    public async Task<IReadOnlyList<string>> Problems()
    {
        List<string> found = [];
        void Unless(bool sound, string problem)
        {
            if (!sound) found.Add(problem);
        }
        var now = clock.GetUtcNow();
        Unless(settings["PublicUrl"]?.StartsWith("https://", StringComparison.Ordinal) == true, "沒有 HTTPS：PUBLIC_URL 要是員工實際使用的 https 網址。");
        Unless(keys.Ready && keys.Current().Certificate.NotAfter > now.AddDays(60).LocalDateTime, "公司憑證沒有設定，或在 60 天內到期。");
        Unless(string.IsNullOrEmpty(settings["Signing:Notice"]), "目前使用測試憑證，簽章沒有法律效力。請換成公司憑證，並設定 SIGNING_TIMESTAMP_URL。");
        Unless(policy.RequireAntivirus, "沒有要求防毒：請設定 REQUIRE_ANTIVIRUS=true。");
        Unless(settings.GetValue<bool>("Backup:Expected") && await db.BackupRuns.AnyAsync(r => r.Problem == null && r.FinishedAt > now.AddHours(-1)), "一小時內沒有成功的備份：請設定 BACKUP_DIR，並確認備份服務正在執行。");
        foreach (var (duty, name) in new[] { (Duty.Security, "資安"), (Duty.Audit, "稽核") })
            Unless(await db.People.CountAsync(p => p.Active && (p.Duties & duty) != 0) >= 2, $"{name}人員不到兩位：需要兩人共同決定的工作會停住。");
        return found;
    }
}
