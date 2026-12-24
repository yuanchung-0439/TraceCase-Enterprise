using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Access;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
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

public sealed record PublishTerms(DateOnly? EffectiveOn = null);

public sealed class PublishOutcome(TraceDb db, AccessPolicy access, JobQueue jobs, SignatureKeys keys, Publishing publishing, OrganizationCalendar calendar) : IApprovalOutcome
{
    public ApprovalKind Kind => ApprovalKind.Publish;

    public async Task Open(Approval approval, Version version, JsonElement? terms)
    {
        var document = await access.Demand(approval.RequesterId, version.DocumentId, DocAction.Edit);
        if (await db.Versions.AnyAsync(v => v.DocumentId == document.Id && v.Number > version.Number))
            throw new Fault("not_latest", "這份文件已有較新的版本，請送審最新版。", 422);
        var chosen = Read(terms, new PublishTerms());
        if (chosen.EffectiveOn < calendar.Today) throw new Fault("bad_terms", "生效日不可早於今天。", 422);
        approval.Terms = JsonSerializer.SerializeToDocument(chosen, JsonSerializerOptions.Web);
        approval.CompanySignature = await db.DocumentTypes.AnyAsync(t => t.Id == document.TypeId && t.Signature == SignatureLevel.S2);
        if (approval.CompanySignature)
        {
            Publishing.DemandPrintable(document.Name);
            if (!keys.Ready) throw new Fault("signing_off", "這類文件需要公司簽章，但平台還沒有設定公司憑證。請洽平台管理員。", 422);
        }
        // Signers decide about a final PDF, so nobody is asked before it exists.
        approval.State = ApprovalState.Preparing;
        jobs.Add(JobKind.Render, version.Id, approval.Id);
        Lifecycle.Move(version, Stage.InReview);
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
        Lifecycle.Move(version, Stage.Approved);
        var chosen = approval.Terms!.Deserialize<PublishTerms>(JsonSerializerOptions.Web)!.EffectiveOn;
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
            return given.Deserialize<T>(JsonSerializerOptions.Web) ?? otherwise;
        }
        catch (JsonException)
        {
            throw new Fault("bad_terms", "申請內容的格式不正確，請重新填寫。", 422);
        }
    }
}
