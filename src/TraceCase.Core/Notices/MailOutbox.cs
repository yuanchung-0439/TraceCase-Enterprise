using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;
using TraceCase.Core.Directory;

namespace TraceCase.Core.Notices;

/// <summary>Without a host nothing is mailed, and notices still appear on the platform.</summary>
public sealed class MailSettings
{
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    /// <summary>Turn off only for a mail server on the same machine.</summary>
    public bool Tls { get; init; } = true;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = "tracecase@localhost";
}

/// <summary>
/// Mails unread notices. A message holds case numbers and links only, because mail leaves the platform's protection.
/// The rows stay locked while a message is sent, so two servers never send the same one.
/// </summary>
public sealed class MailOutbox(TraceDb db, MailSettings settings, PublicAddress address, OrganizationCalendar calendar, ILogger<MailOutbox> log)
{
    public async Task Run(CancellationToken stop = default)
    {
        if (string.IsNullOrEmpty(settings.Host)) return;
        var people = await Ready(db.Notices).Select(n => n.PersonId).Distinct().ToListAsync(stop);
        if (people.Count == 0) return;
        using var smtp = new SmtpClient { Timeout = 15_000 };
        try
        {
            await smtp.ConnectAsync(settings.Host, settings.Port, settings.Tls ? SecureSocketOptions.StartTls : SecureSocketOptions.None, stop);
            if (!string.IsNullOrEmpty(settings.User)) await smtp.AuthenticateAsync(settings.User, settings.Password ?? "", stop);
            foreach (var person in people) await Send(smtp, person, stop);
            await smtp.DisconnectAsync(true, stop);
        }
        catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            log.LogWarning(e, "Could not send mail. It is tried again in a minute");
        }
    }

    async Task Send(SmtpClient smtp, Guid person, CancellationToken stop)
    {
        await using var tx = await db.Database.BeginTransactionAsync(stop);
        var notices = await Ready(db.Notices.FromSql($"select * from notices where person_id = {person} and mailed_at is null for update skip locked"))
            .OrderBy(n => n.Id).ToListAsync(stop);
        if (notices.Count == 0) return;
        var ids = notices.Select(n => n.ApprovalId).ToList();
        var numbers = (await db.Approvals.AsNoTracking().Where(a => ids.Contains(a.Id)).ToListAsync(stop)).ToDictionary(a => a.Id, a => a.Label(calendar));
        var text = new StringBuilder("您在文件管理平台有新的通知：\n\n");
        foreach (var notice in notices)
            text.Append(Line(notice.Kind)).Append(notice.ApprovalId is { } id ? $"（簽核 {numbers[id]}）\n{address.Url}/approvals/{id}\n\n"
                : notice.DocumentId is { } document ? $"\n{address.Url}/documents/{document}\n\n" : $"\n{address.Url}/\n\n");
        text.Append("為了保護內容，郵件不顯示文件名稱。請登入平台查看。\n");
        var message = new MimeMessage
        { Subject = $"文件管理平台：{notices.Count} 則通知", Body = new TextPart("plain") { Text = text.ToString() } };
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(await db.People.Where(p => p.Id == person).Select(p => p.Email!).SingleAsync(stop)));
        try
        {
            await smtp.SendAsync(new SendRequest(message), stop);
            foreach (var notice in notices) notice.MailedAt = calendar.Now;
        }
        catch (SmtpCommandException e)
        {
            // This address or message was refused. The others may still go through.
            log.LogWarning(e, "The mail server refused a message for person {Person}", person);
            foreach (var notice in notices) notice.MailAfter = calendar.Now.AddMinutes(10);
        }
        await db.SaveChangesAsync(stop);
        await tx.CommitAsync(stop);
        db.ChangeTracker.Clear();
    }

    static string Line(NoticeKind kind) => kind switch
    {
        NoticeKind.YourTurn => "有案件等待您簽核",
        NoticeKind.Returned => "您送出的案件已退回",
        NoticeKind.Finished => "您送出的案件已完成",
        NoticeKind.Overdue => "有案件已超過期限",
        NoticeKind.Stuck => "有案件無法繼續，需要您處理",
        NoticeKind.CheckOutEnded => "您簽出的文件已由管理者解除簽出",
        NoticeKind.Mentioned => "有人在文件的討論中提及您",
        NoticeKind.Replied => "有人回覆您的留言",
        NoticeKind.Assigned => "有人交辦事項給您",
        NoticeKind.TaskDue => "您有交辦事項到期",
        NoticeKind.TaskDone => "您交辦的事項已完成",
        NoticeKind.EditHeld => "您參與的線上編輯沒有成為新版本，內容已保留，需要修正",
        NoticeKind.EditExpiring => "您參與的線上編輯內容一天後會移除",
        NoticeKind.EditGivenUp => "您參與的線上編輯內容已被放棄",
        NoticeKind.ReviewDue => "您負責的文件即將需要複審",
        NoticeKind.ReviewOverdue => "您負責的文件已到複審日",
        NoticeKind.HandoverWaiting => "有同仁離職或調職，需要您指定文件的接手人",
        NoticeKind.HandedOver => "有文件交接給您",
        NoticeKind.CaseOpened => "資安中心有新的案件",
        NoticeKind.PolicyProposed => "有分級政策變更等待核准",
        NoticeKind.SignInChanged => "管理員變更了您的密碼、登入方式或電子郵件。如果不是您要求的，請立即聯絡資安人員",
        NoticeKind.CertificateChanged => "管理員變更了您登記的簽章憑證。如果不是您要求的，請立即聯絡資安人員",
        NoticeKind.DutiesChanged => "有職責的帳號被新增、停用，或變更了職責或登入方式，請核對是否正當",
        NoticeKind.AccountProposed => "有帳號的職責或登入方式變更等待核准",
        _ => "有項目即將到期",
    };

    /// <summary>Unread or about the account itself, not older than three days, and wanted now. A daily message covers everything before eight in the morning.</summary>
    IQueryable<Notice> Ready(IQueryable<Notice> notices)
    {
        var (now, morning) = (calendar.Now, calendar.Last(new(8, 0)));
        var oldest = now.AddDays(-3);
        return notices.Where(n => n.MailedAt == null && (n.ReadAt == null || Notifier.Always.Contains(n.Kind)) && n.At > oldest && (n.MailAfter == null || n.MailAfter <= now)
            && db.People.Any(p => p.Id == n.PersonId && p.Active && p.Email != null
                && (Notifier.Always.Contains(n.Kind) || p.MailMode == MailMode.Immediate || p.MailMode == MailMode.Daily && n.At < morning)));
    }
}

/// <summary>Where people open the platform, for links in mail.</summary>
public sealed record PublicAddress(string Url);
