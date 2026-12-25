using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Signing;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Approvals;

/// <summary>What one kind of request means. Every method runs inside the case's transaction.</summary>
public interface IApprovalOutcome
{
    ApprovalKind Kind { get; }
    /// <summary>Whether this person may ask for this. Also stores the terms in a checked form.</summary>
    Task Open(Approval approval, Version version, JsonElement? terms);
    /// <summary>Whether it still makes sense. Runs when submitting and before every approval.</summary>
    Task Check(Approval approval, Version version);
    /// <summary>Runs together with the last approval. Anything but Done means that work is left, and it runs again afterwards.</summary>
    Task<ApprovalState> Apply(Approval approval, Version version);
    /// <summary>Returned to the requester or withdrawn.</summary>
    Task Close(Approval approval, Version version);
}

/// <summary>Signers are the people who sign the PDF themselves, in this order. Only for document types that ask for it.</summary>
public sealed record PublishTerms(DateOnly? EffectiveOn = null, Guid[]? Signers = null);

public sealed class PublishOutcome(TraceDb db, AccessPolicy access, JobQueue jobs, SignatureKeys keys, Roots roots, PersonCertificates cards, Notifier notices, Publishing publishing, CheckOutService checkOuts, OrganizationCalendar calendar) : IApprovalOutcome
{
    /// <summary>How terms are read and stored, for every kind.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } };

    public ApprovalKind Kind => ApprovalKind.Publish;

    public async Task Open(Approval approval, Version version, JsonElement? terms)
    {
        var document = await access.Demand(approval.RequesterId, version.DocumentId, DocAction.Edit);
        await LowerLevelOutcome.DemandNotMoving(db, document.Id);
        await checkOuts.DemandEditable(approval.RequesterId, document.Id);
        if (await db.Versions.AnyAsync(v => v.DocumentId == document.Id && v.Number > version.Number && v.Safety != Safety.Blocked))
            throw new Fault("not_latest", "這份文件已有較新的版本，請送審最新版。", 422);
        var chosen = Read(terms, new PublishTerms());
        if (chosen.EffectiveOn < calendar.Today) throw new Fault("bad_terms", "生效日不可早於今天。", 422);
        var level = await db.DocumentTypes.Where(t => t.Id == document.TypeId).Select(t => (SignatureLevel?)t.Signature).SingleOrDefaultAsync();
        approval.CompanySignature = level == SignatureLevel.S2;
        if (level == SignatureLevel.S3)
        {
            Publishing.DemandPrintable(document.Name);
            if (!roots.Personal) throw new Fault("signing_off", "這類文件需要個人憑證簽章，但平台還沒有設定發行機構。請洽平台管理員。", 422);
            var signers = chosen.Signers ?? [];
            if (signers.Length is < 1 or > 5 || signers.Distinct().Count() != signers.Length || await cards.Able().CountAsync(p => signers.Contains(p.Id)) != signers.Length)
                throw new Fault("bad_signers", "請依順序選擇 1 到 5 位簽章人。每個人只能選一次，而且要有登記過、還在有效期間的個人憑證。", 422);
            approval.Signatures.AddRange(signers.Select((person, i) => new PersonalSignature { Order = i + 1, PersonId = person }));
        }
        else chosen = chosen with { Signers = null };
        approval.Terms = JsonSerializer.SerializeToDocument(chosen, Json);
        if (approval.CompanySignature)
        {
            Publishing.DemandPrintable(document.Name);
            if (!keys.Ready) throw new Fault("signing_off", "這類文件需要公司簽章，但平台還沒有設定公司憑證。請洽平台管理員。", 422);
        }
        // Signers decide about a final PDF, so nobody is asked before it exists.
        approval.State = ApprovalState.Preparing;
        jobs.Add(JobKind.Render, version.Id, approval.Id);
        Lifecycle.Move(version, Stage.InReview);
        await checkOuts.Finish(approval.RequesterId, document.Id);
        // Also changes the revision, so an edit that was already on its way is refused.
        document.UpdatedAt = calendar.Now;
    }

    public Task Check(Approval approval, Version version)
    {
        if (version.Document.TypeId is null) throw new Fault("type_required", "請先在文件資料選擇文件類型，再送審。", 422);
        if (version.Level == Level.L5) throw new Fault("l5_not_available", "L5 極機密文件的發布尚未開放。", 422);
        return version.Safety == Safety.Available ? Task.CompletedTask : throw AccessPolicy.NotReady();
    }

    public async Task<ApprovalState> Apply(Approval approval, Version version)
    {
        if (approval.CompanySignature && approval.Rendition!.SignedAt is null)
        {
            jobs.Add(JobKind.Seal, version.Id, approval.Id);
            return ApprovalState.Signing;
        }
        if (approval.NextSigner is { } next)
        {
            notices.Tell(next.PersonId, NoticeKind.YourTurn, approval.Id);
            return ApprovalState.Signing;
        }
        Lifecycle.Move(version, Stage.Approved);
        var chosen = approval.Terms!.Deserialize<PublishTerms>(Json)!.EffectiveOn;
        version.EffectiveOn = chosen > calendar.Today ? chosen : calendar.Today;
        await publishing.PutIntoForce(version.DocumentId);
        return ApprovalState.Done;
    }

    public Task Close(Approval approval, Version version)
    {
        Lifecycle.Move(version, Stage.Draft);
        return Task.CompletedTask;
    }

    public static T Read<T>(JsonElement? terms, T otherwise) where T : class
    {
        if (terms is not { ValueKind: not JsonValueKind.Null } given) return otherwise;
        try
        {
            return given.Deserialize<T>(Json) ?? otherwise;
        }
        catch (JsonException)
        {
            throw new Fault("bad_terms", "申請內容的格式不正確，請重新填寫。", 422);
        }
    }
}

/// <summary>One download of a file that is too sensitive to be taken freely.</summary>
public sealed class DownloadOutcome(TraceDb db, AccessPolicy access, OrganizationCalendar calendar, Security.LevelPolicies policies) : IApprovalOutcome
{
    public ApprovalKind Kind => ApprovalKind.Download;

    public async Task Open(Approval approval, Version version, JsonElement? terms)
    {
        if (await access.OnlyDeciding(approval.RequesterId, version.DocumentId)) throw DocumentService.ReadingOnly();
        if (LevelRules.Of(version) == Level.L5) throw DocumentService.TopLevel();
        if (await policies.Download(LevelRules.Of(version)) != DownloadRule.Approval) throw new Fault("not_needed", "這份文件可以直接下載，不需要申請。", 422);
        if (await db.Approvals.AnyAsync(a => a.Kind == Kind && a.VersionId == version.Id && a.RequesterId == approval.RequesterId && a.State == ApprovalState.Open)
            || await db.DownloadPasses.AnyAsync(p => p.VersionId == version.Id && p.PersonId == approval.RequesterId && p.UsedAt == null && p.Until > calendar.Now))
            throw new Fault("already_requested", "你已經申請過，請等待核准，或使用還有效的下載許可。");
    }

    public async Task Check(Approval approval, Version version)
    {
        if (LevelRules.Of(version) == Level.L5) throw DocumentService.TopLevel();
        try { await access.DemandContent(approval.RequesterId, version.Id); }
        catch (Fault) { throw new Fault("requester_access", "申請人目前已無法檢視這份文件，不能核准。請退回案件。"); }
    }

    public async Task<ApprovalState> Apply(Approval approval, Version version)
    {
        db.DownloadPasses.Add(new()
        {
            ApprovalId = approval.Id, PersonId = approval.RequesterId, VersionId = version.Id,
            Until = calendar.Now.AddMinutes((await policies.Current()).DownloadMinutes),
        });
        return ApprovalState.Done;
    }

    public Task Close(Approval approval, Version version) => Task.CompletedTask;
}

/// <summary>Detected is what the inspection found, so signers see when the request goes below it.</summary>
public sealed record LowerLevelTerms(Level? Level = null, Level? From = null, Level? Detected = null);

public sealed class LowerLevelOutcome(TraceDb db, AccessPolicy access, JobQueue jobs) : IApprovalOutcome
{
    static readonly ApprovalState[] Unfinished = [ApprovalState.Open, ApprovalState.Signing, ApprovalState.Failed];

    public ApprovalKind Kind => ApprovalKind.LowerLevel;

    public static Level Target(Approval approval) => approval.Terms!.Deserialize<LowerLevelTerms>(PublishOutcome.Json)!.Level!.Value;

    public async Task Open(Approval approval, Version version, JsonElement? terms)
    {
        var document = await access.Demand(approval.RequesterId, version.DocumentId, DocAction.Edit);
        if (document.CurrentVersion != version.Number) throw new Fault("not_latest", "只能調降目前版本的分級，請重新整理頁面。", 422);
        var from = LevelRules.Of(version);
        if (PublishOutcome.Read(terms, new LowerLevelTerms()).Level is not { } to || !Enum.IsDefined(to) || to >= from)
            throw new Fault("bad_level", $"新的分級必須低於目前的 {from}。", 422);
        if (await db.Approvals.AnyAsync(a => a.Kind == Kind && a.DocumentId == document.Id && Unfinished.Contains(a.State)))
            throw new Fault("already_requested", "這份文件已有調降分級的申請在處理。");
        var detected = version.Findings?.Deserialize<InspectResult>(Contract.Json)?.Level;
        approval.Terms = JsonSerializer.SerializeToDocument(new LowerLevelTerms(to, from, detected), PublishOutcome.Json);
    }

    public Task Check(Approval approval, Version version) => Lifecycle.DemandNotInReview(db, version.DocumentId);

    /// <summary>The level changes once the file is in its new place.</summary>
    public Task<ApprovalState> Apply(Approval approval, Version version)
    {
        if (version.Level <= Target(approval)) return Task.FromResult(ApprovalState.Done);
        jobs.Add(JobKind.Relocate, version.Id, approval.Id);
        return Task.FromResult(ApprovalState.Signing);
    }

    public Task Close(Approval approval, Version version) => Task.CompletedTask;

    /// <summary>Final PDFs move together with the file, so no new one may appear meanwhile.</summary>
    public static async Task DemandNotMoving(TraceDb db, Guid documentId)
    {
        if (await db.Approvals.AnyAsync(a => a.Kind == ApprovalKind.LowerLevel && a.DocumentId == documentId && (a.State == ApprovalState.Signing || a.State == ApprovalState.Failed)))
            throw new Fault("moving", "這份文件正在調降分級，完成後才能送審。");
    }
}
