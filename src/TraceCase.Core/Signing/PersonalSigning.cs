using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Jobs;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Signing;

/// <summary>Which authorities the platform believes. Read each time, so a renewed file needs no restart.</summary>
public sealed class Roots(IConfiguration configuration)
{
    public bool Personal => configuration["Signing:PersonalRootsPath"] is { Length: > 0 } path && new FileInfo(path) is { Exists: true, Length: > 0 };
    public string People() => File.ReadAllText(configuration["Signing:PersonalRootsPath"] ?? throw new InvalidOperationException("Signing:PersonalRootsPath is not set."));
    public string Company() => File.ReadAllText(configuration["Signing:RootsPath"] ?? throw new InvalidOperationException("Signing:RootsPath is not set."));
    /// <summary>Time stamps come from the company's side even when a person signs.</summary>
    public string[] All() => [.. new[] { configuration["Signing:RootsPath"], Personal ? configuration["Signing:PersonalRootsPath"] : null }.OfType<string>().Where(p => p.Length > 0).Distinct().Select(File.ReadAllText)];
}

/// <summary>The cards that administrators have matched to people.</summary>
public sealed class PersonCertificates(TraceDb db, AuditLog audit, Notices.Notifier notices, Roots roots, TimeProvider clock)
{
    static Fault Bad(string why) => new("bad_certificate", why, 422);

    public async Task<PersonCertificate> Register(Guid actor, Guid person, byte[] file)
    {
        if (!roots.Personal) throw new Fault("signing_off", "平台還沒有設定個人憑證的發行機構，請先完成部署設定。", 422);
        X509Certificate2Collection given = [], anchors = [];
        try
        {
            if (file.AsSpan().TrimStart(" \r\n\t"u8).StartsWith("-----"u8)) given.ImportFromPem(System.Text.Encoding.ASCII.GetString(file));
            else given.Add(X509CertificateLoader.LoadCertificate(file));
        }
        catch (CryptographicException) { }
        if (given.Count == 0) throw Bad("這個檔案不是憑證。請選擇 .cer、.crt 或 .pem 檔。");
        anchors.ImportFromPem(roots.People());
        var (card, now) = (given[0], clock.GetUtcNow());
        if (now < card.NotBefore || now > card.NotAfter) throw Bad("這張憑證不在有效期間內。");
        if (!RevocationLists.Trusted(card, anchors, given)) throw Bad("這張憑證不是由平台信任的機構發行。");
        // The independent check asks for the same.
        if (card.Extensions.OfType<X509KeyUsageExtension>().Any(u => !u.KeyUsages.HasFlag(X509KeyUsageFlags.NonRepudiation))) throw Bad("這張憑證不能用來簽署文件，請改用簽章用的憑證。");
        await using var tx = await db.Database.BeginTransactionAsync();
        if (!await db.People.AnyAsync(p => p.Id == person)) throw AccessPolicy.Missing();
        var (print, subject, until) = (Convert.ToHexStringLower(SHA256.HashData(card.RawData)), card.GetNameInfo(X509NameType.SimpleName, false), new DateTimeOffset(card.NotAfter).ToUniversalTime());
        var entry = await db.PersonCertificates.SingleOrDefaultAsync(c => c.PersonId == person);
        if (entry is null) db.PersonCertificates.Add(entry = new() { PersonId = person, Raw = card.RawData, Thumbprint = print, Subject = subject, NotAfter = until });
        else (entry.Raw, entry.Thumbprint, entry.Subject, entry.NotAfter) = (card.RawData, print, subject, until);
        audit.Append(new(actor, "person.certificate", "ok", Detail: new { person, thumbprint = print, subject, until }));
        if (actor != person) notices.Tell(person, Notices.NoticeKind.CertificateChanged);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { throw new Fault("certificate_taken", "這張憑證已經登記給另一位同仁。"); }
        await tx.CommitAsync();
        return entry;
    }

    public async Task Remove(Guid actor, Guid person)
    {
        var entry = await db.PersonCertificates.SingleOrDefaultAsync(c => c.PersonId == person) ?? throw AccessPolicy.Missing();
        db.PersonCertificates.Remove(entry);
        audit.Append(new(actor, "person.certificate", "ok", Detail: new { person, removed = entry.Thumbprint }));
        if (actor != person) notices.Tell(person, Notices.NoticeKind.CertificateChanged);
        await db.SaveChangesAsync();
    }

    /// <summary>People who can be named as signers now.</summary>
    public IQueryable<Person> Able() => db.People.Where(p => p.Active && db.PersonCertificates.Any(c => c.PersonId == p.Id && c.NotAfter > clock.GetUtcNow()));
}

/// <summary>Hands the approved PDF to the next signer and takes the signed one back.</summary>
public sealed class PersonalSigning(TraceDb db, ApprovalService approvals, ObjectStore objects, JobQueue jobs, AuditLog audit, TimeProvider clock)
{
    static Fault NotYourTurn() => new("not_your_turn", "目前不是由你簽章，或這一份已經有人完成。請重新整理頁面。");

    static PersonalSignature Turn(Guid actor, Approval approval) =>
        approval.State == ApprovalState.Signing && approval.NextSigner is { } next && next.PersonId == actor ? next : throw NotYourTurn();

    /// <summary>What the next signature goes on top of.</summary>
    internal static (string Key, string Sha256, long Size) Given(Approval approval)
    {
        var last = approval.Signatures.Where(s => s.SignedAt is not null).MaxBy(s => s.Order);
        return last is null ? (approval.Rendition!.Key("rendition.pdf"), approval.Rendition.Sha256, approval.Rendition.Size) : (last.Key!, last.Sha256!, last.Size);
    }

    public async Task<(Stream Content, string Name)> File(Guid actor, Guid id)
    {
        var approval = await approvals.Find(actor, id);
        Turn(actor, approval);
        var version = await db.Versions.AsNoTracking().Include(v => v.Document).SingleAsync(v => v.Id == approval.VersionId);
        var content = await objects.Open(version.Zone, Given(approval).Key);
        audit.Append(new(actor, "approval.signing-file", "ok", version.Document.SpaceId, version.DocumentId, version.Id, new { approval = id }));
        await db.SaveChangesAsync();
        return (content, Path.GetFileNameWithoutExtension(version.Document.Name) + "（待簽章）.pdf");
    }

    public async Task Receive(Guid actor, Guid id, byte[] file)
    {
        var approval = await approvals.Find(actor, id);
        var (order, given) = (Turn(actor, approval).Order, Given(approval));
        DemandFree(approval);
        var version = await db.Versions.AsNoTracking().Include(v => v.Document).SingleAsync(v => v.Id == approval.VersionId);
        using (var before = new MemoryStream())
        {
            await using (var source = await objects.Open(version.Zone, given.Key)) await source.CopyToAsync(before);
            // A signature is added at the end. Anything else is another file, or one that was saved again.
            if (!file.AsSpan().StartsWith(before.GetBuffer().AsSpan(0, (int)before.Length)))
                throw new Fault("not_this_file", "這不是平台交給你的那份 PDF，或內容已被改動。請重新下載，直接加上簽章後儲存，不要另外列印或轉檔。", 422);
            if (!CompanySigner.Gaps(file).Any(g => g.Before > before.Length)) throw new Fault("not_signed", "這份 PDF 還沒有加上你的簽章。", 422);
        }
        var key = SealOutcome.Folder(id) + $"personal-{order}-{Guid.NewGuid():n}.pdf";
        await objects.Write(version.Zone, key, new MemoryStream(file));

        await using var tx = await db.Database.BeginTransactionAsync();
        (approval, version) = await approvals.Load(actor, id);
        var turn = Turn(actor, approval);
        DemandFree(approval);
        (turn.CheckKey, turn.Sha256, turn.Size, turn.ReceivedAt, turn.Problem) = (key, Convert.ToHexStringLower(SHA256.HashData(file)), file.Length, clock.GetUtcNow(), null);
        jobs.Add(JobKind.VerifyPersonal, version.Id, id);
        approvals.Log(actor, "receive", approval, version, new { order, turn.Sha256 });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    static void DemandFree(Approval approval)
    {
        if (approval.NextSigner!.CheckKey is not null) throw new Fault("checking", "你送出的檔案正在檢查，請稍候。");
    }

    public async Task Decline(Guid actor, Guid id, string comment)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var (approval, version) = await approvals.Load(actor, id);
        var turn = Turn(actor, approval);
        var why = Organization.Text(comment, "不簽署的原因", 1000, lines: true);
        await approvals.Close(approval, version, ApprovalState.Returned);
        approval.Problem = why;
        approvals.Log(actor, "decline", approval, version, new { turn.Order, comment = why });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    /// <summary>The first rule that the file breaks, or null.</summary>
    internal static string? Judge(PersonalResult found, string? registered, bool last, DateTimeOffset approved, DateTimeOffset now) => found switch
    {
        { Valid: false } or { WholeFile: false } => "signature_invalid",
        _ when registered is null || found.Certificate != registered => "wrong_certificate",
        { Revoked: true } => "revoked",
        { Trusted: false } => "not_trusted",
        { Unchanged: false } or { Added: not 1 } => "content_differs",
        { EarlierSignaturesValid: false } => "earlier_broken",
        { Timestamp: { } at } when at < approved.AddMinutes(-5) || at > now.AddMinutes(5) => "bad_time",
        { Locked: true } when !last => "locked",
        _ => null,
    };

    public static string? Text(string? problem) => problem switch
    {
        null => null,
        "signature_invalid" => "簽章無效，或簽章之後檔案又被改動。",
        "wrong_certificate" => "這不是登記在你名下的憑證。",
        "revoked" => "你的憑證已被發行機構廢止，請洽平台管理員。",
        "not_trusted" => "憑證沒有通過發行機構的驗證，可能已過期。",
        "content_differs" => "除了你的簽章，檔案還有其他改動。請重新下載後只加上一個簽章。",
        "earlier_broken" => "你的檔案讓前一位的簽章失效。請重新下載後再簽一次。",
        "bad_time" => "簽章時間早於核准，或電腦時間不正確。",
        "locked" => "你的簽章鎖定了檔案，後面的人無法再簽。請在簽章程式取消「簽署後鎖定文件」。",
        _ => "檢查時發生錯誤，請再送一次。",
    };
}
