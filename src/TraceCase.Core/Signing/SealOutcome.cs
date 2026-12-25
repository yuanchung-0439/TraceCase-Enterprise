using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Storage;
using Version = TraceCase.Core.Documents.Version;

namespace TraceCase.Core.Signing;

/// <summary>
/// Takes a published file from its final PDF to a checked signature: Render, people approve, Seal, Sign, Verify.
/// The engine does the first, second and last step and reports facts. This decides what they mean.
/// </summary>
public sealed class SealOutcome(TraceDb db, JobQueue jobs, ObjectStore objects, ApprovalService approvals, CompanySigner signer, SignatureKeys keys,
    Roots roots, RevocationLists lists, Notifier notices, AuditLog audit, OrganizationCalendar calendar, IConfiguration configuration)
{
    public const long PdfLimit = 48 * 1024 * 1024, OtherLimit = 8 * 1024 * 1024;
    const string Final = "rendition.pdf", Prepared = "prepared.pdf", Diff = "diff.json";

    static string Folder(Job job) => Folder(job.ApprovalId!.Value) + $"{job.Lease:n}";
    /// <summary>Everything made for one case.</summary>
    public static string Folder(Guid approvalId) => $"approvals/{approvalId:n}/";
    static string Page(int number) => $"page-{number}.webp";
    static Fault BadResult() => new("bad_result", "回報內容和送來的檔案不一致。", 422);

    /// <summary>Where a file of this job goes. The engine may only write what its job is for.</summary>
    public static (string Key, long Limit) Output(Job job, string name) => (job.Kind, name) switch
    {
        (JobKind.Render, Final) or (JobKind.Seal or JobKind.Extend, Prepared) => ($"{Folder(job)}/{name}", PdfLimit),
        (JobKind.Render, Diff) => ($"{Folder(job)}/{name}", OtherLimit),
        (JobKind.Render, _) when Enumerable.Range(1, Version.MaxPages).Any(n => Page(n) == name) => ($"{Folder(job)}/{name}", OtherLimit),
        _ => throw new Fault("bad_output", "這項工作不接受這個檔案。", 422),
    };

    Task<Approval> Case(Job job) => ApprovalService.Whole(db.Approvals.AsNoTracking().Where(a => a.Id == job.ApprovalId)).SingleAsync();

    /// <summary>The final PDF of the version readers use now.</summary>
    async Task<(Rendition File, Version Version)?> InForce(Job job)
    {
        var version = await db.Versions.AsNoTracking().Include(v => v.Document).Where(v => v.DocumentId == job.Version.DocumentId && v.Id != job.VersionId)
            .Where(Lifecycle.InForce(calendar.Today)).OrderByDescending(v => v.Number).FirstOrDefaultAsync();
        if (version is null) return null;
        var file = await db.Renditions.AsNoTracking().Where(r => r.VersionId == version.Id && db.Approvals.Any(a => a.Id == r.ApprovalId && a.State == ApprovalState.Done))
            .OrderByDescending(r => r.Id).FirstOrDefaultAsync();
        return file is null ? null : (file, version);
    }

    public async Task<JobTicket> Ticket(Job job, JobTicket basic)
    {
        JobInput Input(string sha256, long size, string name, string what = "input") => new($"/internal/jobs/{job.Id}/{what}", sha256, size, name);
        if (job.Kind == JobKind.Render)
            return basic with { Previous = await InForce(job) is { } old ? Input(old.File.Sha256, old.File.Size, Final, "previous") : null };
        var approval = await Case(job);
        var file = approval.Rendition!;
        switch (job.Kind)
        {
            case JobKind.Seal:
                return basic with { Input = Input(file.Sha256, file.Size, Final), Stamp = await Stamp(approval, job.Version) };
            case JobKind.VerifyPersonal:
                var (next, given) = (approval.NextSigner!, PersonalSigning.Given(approval));
                var card = await db.PersonCertificates.Where(c => c.PersonId == next.PersonId).Select(c => c.Raw).SingleOrDefaultAsync();
                return basic with
                {
                    Input = Input(next.Sha256!, next.Size, "signed.pdf"), Previous = Input(given.Sha256, given.Size, Final, "previous"), Roots = roots.All(),
                    Crls = await lists.For(await Read(job.Version.Zone, next.CheckKey!), roots.All(), card is null ? [] : [X509CertificateLoader.LoadCertificate(card)]),
                };
            case JobKind.Extend:
                return basic with
                { Input = Input(file.SignedSha256!, file.SignedSize, "signed.pdf"), Roots = roots.All(), Crls = await lists.For(await Read(job.Version.Zone, file.SignedKey!), roots.All(), []) };
            default:
                return file.SignedAt is null
                    ? basic with { Input = Input(file.SignedSha256!, file.SignedSize, "signed.pdf"), Roots = [roots.Company()] }
                    : basic with { Input = Input(file.ExtendedSha256!, file.ExtendedSize, "signed.pdf"), Roots = roots.All() };
        }
    }

    /// <summary>What the engine reads for this job.</summary>
    public async Task<(Zone Zone, string Key)> Source(Job job, bool previous)
    {
        if (previous && job.Kind == JobKind.VerifyPersonal) return (job.Version.Zone, PersonalSigning.Given(await Case(job)).Key);
        if (previous) return job.Kind == JobKind.Render && await InForce(job) is { } old ? (old.Version.Zone, old.File.Key(Final)) : throw AccessPolicy.Missing();
        if (job.Kind is not (JobKind.Seal or JobKind.Verify or JobKind.VerifyPersonal or JobKind.Extend)) return (job.Version.Zone, job.Version.ObjectKey!);
        var approval = await Case(job);
        var file = approval.Rendition!;
        return (job.Version.Zone, job.Kind switch
        {
            JobKind.Seal => file.Key(Final),
            JobKind.VerifyPersonal => approval.NextSigner?.CheckKey ?? throw AccessPolicy.Missing(),
            JobKind.Verify when file.SignedAt is not null => file.ExtendedKey!,
            _ => file.SignedKey!,
        });
    }

    async Task<Stamp> Stamp(Approval approval, Version version)
    {
        var given = Counting(approval).ToList();
        var ids = given.SelectMany(g => new[] { g.Decision.PersonId, g.Decision.OnBehalfOfId ?? g.Decision.PersonId }).Distinct().ToList();
        var names = await db.People.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name);
        return new(version.Document.Name, approval.Label(calendar), version.Number, version.Sha256!, keys.Current().Certificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false),
            [.. given.Select(g => new StampRow(g.Step.Name, names[g.Decision.PersonId] + (g.Decision.OnBehalfOfId is { } of ? $"（代理{names[of]}）" : ""),
                $"{calendar.At(g.Decision.At):yyyy-MM-dd HH:mm}"))], configuration["Signing:Notice"] is { Length: > 0 } notice ? notice : null);
    }

    /// <summary>The approvals that led here, in order.</summary>
    static IEnumerable<(ApprovalStep Step, Decision Decision)> Counting(Approval approval) =>
        from step in approval.Steps.OrderBy(s => s.Order)
        from decision in step.Active.SelectMany(s => s.Decisions).Where(d => d.Verdict == Verdict.Approved && d.Round == step.Round).OrderBy(d => d.At)
        select (step, decision);

    /// <summary>Closes the job. The change is skipped when the case went on without it, for example because it was withdrawn.</summary>
    async Task Step(Guid id, Guid lease, ApprovalState expected, Func<Approval, Version, Task> change)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await jobs.Hold(id, lease);
        job.State = JobState.Done;
        if (await approvals.Working(job.ApprovalId!.Value, expected) is { } approval)
        {
            approval.Problem = null; // An outage is over.
            await change(approval, job.Version);
        }
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task Rendered(Guid id, Guid lease, RenderResult result)
    {
        if (result.Notice is null ? result.Pages is < 1 or > Version.MaxPages : result.Pages != 0) throw BadResult();
        var job = await jobs.Check(id, lease);
        Rendition? file = null;
        if (result.Notice is null)
        {
            var there = await objects.List(job.Version.Zone, Folder(job) + "/");
            string[] promised = [Final, .. Enumerable.Range(1, result.Pages).Select(Page), .. result.Changes is null ? Array.Empty<string>() : [Diff]];
            if (promised.Any(name => !there.Contains($"{Folder(job)}/{name}"))) throw BadResult();
            // The digest people approve is taken from what is stored, not from what the engine says.
            var body = await Read(job.Version.Zone, $"{Folder(job)}/{Final}");
            file = new()
            {
                ApprovalId = job.ApprovalId!.Value, VersionId = job.VersionId, Sha256 = Digest(body), Size = body.Length,
                Pages = result.Pages, Changes = result.Changes, Signatures = result.Signatures, Folder = Folder(job),
            };
        }
        await Step(id, lease, ApprovalState.Preparing, async (approval, version) =>
        {
            if (file is null && approval.NeedsPdf)
            {
                await approvals.Refuse(approval, version, result.Notice!);
                return;
            }
            if (file is not null) db.Renditions.Add(approval.Rendition = file);
            await approvals.Ready(approval);
        });
    }

    public async Task SealPrepared(Guid id, Guid lease, SealResult result)
    {
        var folder = Folder(await jobs.Check(id, lease));
        await Step(id, lease, ApprovalState.Signing, (approval, version) =>
        {
            var file = approval.Rendition!;
            (file.PreparedKey, file.SealBefore, file.SealAfter) = ($"{folder}/{Prepared}", result.Before, result.After);
            jobs.Add(JobKind.Sign, version.Id, approval.Id);
            return Task.CompletedTask;
        });
    }

    public async Task Sign(Guid id, Guid lease, CancellationToken stop)
    {
        var job = await jobs.Check(id, lease);
        var approval = await Case(job);
        var file = approval.Rendition!;
        var approved = await Read(job.Version.Zone, file.Key(Final), stop);
        var digest = Digest(approved);
        // Decisions cannot be changed, not even in the database, so they are the last word on what was approved.
        var given = Counting(approval).ToList();
        if (digest != file.Sha256 || given.Count == 0 || given.Any(g => g.Decision.Sha256 != digest)) throw new SealRefused("approved_changed");
        var prepared = await Read(job.Version.Zone, file.PreparedKey!, stop);
        await Signed(id, lease, await signer.Sign(prepared, new(file.SealBefore, file.SealAfter, prepared.Length), approved, stop));
    }

    public async Task Signed(Guid id, Guid lease, Sealed result)
    {
        var job = await jobs.Check(id, lease);
        var key = $"{Folder(job)}/signed.pdf";
        await objects.Write(job.Version.Zone, key, new MemoryStream(result.Pdf));
        await Step(id, lease, ApprovalState.Signing, async (approval, version) =>
        {
            var file = approval.Rendition!;
            (file.SignedKey, file.SignedSha256, file.SignedSize, file.CertificateThumbprint) = (key, Digest(result.Pdf), result.Pdf.Length, result.Certificate.Thumbprint);
            jobs.Add(JobKind.Verify, version.Id, approval.Id);
            var (now, lately) = (calendar.Now, calendar.Now.AddDays(-7));
            if (result.Certificate.NotAfter - now.LocalDateTime < TimeSpan.FromDays(30) && !await db.Notices.AnyAsync(n => n.Kind == NoticeKind.Expiring && n.ApprovalId == null && n.At > lately))
                foreach (var person in await notices.With(Duty.PlatformAdmin)) notices.Tell(person, NoticeKind.Expiring);
        });
    }

    /// <summary>The person keeps their turn and may send another file.</summary>
    void Refuse(Approval approval, Version version, string problem, object? found = null)
    {
        if (approval.NextSigner is not { CheckKey: not null } next) return;
        (next.CheckKey, next.Problem) = (null, problem);
        notices.Tell(next.PersonId, NoticeKind.YourTurn, approval.Id);
        approvals.Log(null, "refuse-signature", approval, version, new { next.Order, problem, found });
    }

    public Task SignedByPerson(Guid id, Guid lease, PersonalResult result) => Step(id, lease, ApprovalState.Signing, async (approval, version) =>
    {
        if (approval.NextSigner is not { CheckKey: not null } next) return;
        var card = await db.PersonCertificates.Where(c => c.PersonId == next.PersonId).Select(c => c.Thumbprint).SingleOrDefaultAsync();
        var last = approval.Signatures.Count(s => s.SignedAt is null) == 1;
        if (PersonalSigning.Judge(result, card, last, Counting(approval).Max(g => g.Decision.At), calendar.Now) is { } problem)
        {
            Refuse(approval, version, problem, result);
            return;
        }
        (next.Key, next.CheckKey, next.Thumbprint, next.TimeStamped, next.SignedAt) =
            (next.CheckKey, null, card, result.Timestamp is not null, (result.Timestamp ?? next.ReceivedAt!.Value).ToUniversalTime());
        audit.Append(new(null, "approval.sign.personal", "ok", version.Document.SpaceId, version.DocumentId, version.Id, new
        { approval = approval.Id, next.Order, person = next.PersonId, approved = approval.Rendition!.Sha256, signed = next.Sha256, certificate = card, at = next.SignedAt, next.TimeStamped }));
        if (last)
        {
            var file = approval.Rendition!;
            (file.SignedKey, file.SignedSha256, file.SignedSize, file.CertificateThumbprint, file.SignedAt) = (next.Key, next.Sha256, next.Size, card, next.SignedAt);
        }
        await approvals.Complete(approval, version);
    });

    public async Task ExtendPrepared(Guid id, Guid lease, SealResult result)
    {
        var job = await jobs.Check(id, lease);
        var key = $"{Folder(job)}/{Prepared}";
        await Archive(job, key, (file, version) =>
        {
            (file.PreparedKey, file.SealBefore, file.SealAfter) = (key, result.Before, result.After);
            jobs.Add(JobKind.Stamp, version.Id, file.ApprovalId);
        });
    }

    public async Task Stamp(Guid id, Guid lease, CancellationToken stop)
    {
        var job = await jobs.Check(id, lease);
        var file = (await Case(job)).Rendition!;
        var signed = await Read(job.Version.Zone, file.SignedKey!, stop);
        if (Digest(signed) != file.SignedSha256) throw new SealRefused("integrity");
        var pdf = await signer.TimeStamp(await Read(job.Version.Zone, file.PreparedKey!, stop), new(file.SealBefore, file.SealAfter, 0), signed, stop);
        var key = $"{Folder(job)}/extended.pdf";
        await objects.Write(job.Version.Zone, key, new MemoryStream(pdf), stop);
        await Archive(job, key, (current, version) =>
        {
            (current.ExtendedKey, current.ExtendedSha256, current.ExtendedSize) = (key, Digest(pdf), pdf.Length);
            jobs.Add(JobKind.Verify, version.Id, current.ApprovalId);
        });
    }

    /// <summary>For work after the case is done. The document may have been moved or destroyed since the file was read.</summary>
    async Task Archive(Job job, string key, Action<Rendition, Version> change)
    {
        var gone = false;
        await Step(job.Id, job.Lease!.Value, ApprovalState.Done, (approval, version) =>
        {
            gone = version.Document.DestroyedAt is not null;
            if (!gone && version.Zone != job.Version.Zone) throw new IOException("The document was moved meanwhile.");
            if (!gone) change(approval.Rendition!, version);
            return Task.CompletedTask;
        });
        if (gone) await objects.Delete(job.Version.Zone, key);
    }

    public async Task Verified(Guid id, Guid lease, VerifyResult result)
    {
        var archived = (await Case(await jobs.Check(id, lease))).Rendition!.SignedAt is not null;
        await (archived ? VerifiedLongTerm(id, lease, result) : VerifiedSeal(id, lease, result));
    }

    Task VerifiedLongTerm(Guid id, Guid lease, VerifyResult result) => Step(id, lease, ApprovalState.Done, (approval, version) =>
    {
        var file = approval.Rendition!;
        var good = result is { Valid: true, Trusted: true, WholeFile: true, EarlierSignaturesValid: true, Timestamp: not null };
        if (good) file.LongTermAt = calendar.Now;
        audit.Append(new(null, "approval.long-term", good ? "ok" : "failed", version.Document.SpaceId, version.DocumentId, version.Id, new
        { approval = approval.Id, signed = file.SignedSha256, extended = file.ExtendedSha256, found = good ? null : result }));
        return Task.CompletedTask;
    });

    Task VerifiedSeal(Guid id, Guid lease, VerifyResult result) => Step(id, lease, ApprovalState.Signing, async (approval, version) =>
    {
        var file = approval.Rendition!;
        var signedAfter = Counting(approval).Max(g => g.Decision.At).AddMinutes(-5);
        if (result is not { Valid: true, Trusted: true, WholeFile: true, EarlierSignaturesValid: true, Timestamp: { } at } || at < signedAfter || at > calendar.Now.AddMinutes(5))
        {
            await approvals.Fail(approval, version, "check_failed", result);
            return;
        }
        file.SignedAt = at.ToUniversalTime();
        audit.Append(new(null, "approval.sign", "ok", version.Document.SpaceId, version.DocumentId, version.Id, new
        { approval = approval.Id, original = version.Sha256, approved = file.Sha256, signed = file.SignedSha256, certificate = file.CertificateThumbprint, timestamp = file.SignedAt }));
        await approvals.Complete(approval, version);
    });

    /// <summary>The job failed for good. Runs inside the transaction that holds it.</summary>
    public async Task GaveUp(Job job)
    {
        var rendering = job.Kind == JobKind.Render;
        if (await approvals.Working(job.ApprovalId!.Value, rendering ? ApprovalState.Preparing : ApprovalState.Signing) is not { } approval) return;
        // Without a company signature the final PDF only helps signers. They still have the normal preview.
        if (rendering && !approval.NeedsPdf) await approvals.Ready(approval);
        else if (job.Kind == JobKind.VerifyPersonal) Refuse(approval, job.Version, "check_failed");
        else await approvals.Fail(approval, job.Version, job.Error ?? "error");
    }

    async Task<byte[]> Read(Zone zone, string key, CancellationToken stop = default)
    {
        await using var source = await objects.Open(zone, key, stop);
        using var all = new MemoryStream();
        await source.CopyToAsync(all, stop);
        return all.ToArray();
    }

    static string Digest(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));
}

/// <summary>For reading the final PDF while a case is open.</summary>
public sealed class RenditionFiles(AccessPolicy access, ApprovalService approvals, ObjectStore objects, AuditLog audit, Security.LevelPolicies policies, TraceDb db)
{
    public Task<Stream> Page(Guid actor, Guid approval, int number) => Open(actor, approval, r => number >= 1 && number <= r.Pages, $"page-{number}.webp", "approval.page", new { approval, page = number });
    public Task<Stream> Diff(Guid actor, Guid approval) => Open(actor, approval, r => r.Changes is not null, "diff.json", "approval.diff", new { approval });

    async Task<Stream> Open(Guid actor, Guid id, Func<Rendition, bool> exists, string name, string action, object detail)
    {
        var approval = await approvals.Find(actor, id);
        if (approval.Rendition is not { } file || !exists(file)) throw AccessPolicy.Missing();
        var version = await access.DemandContent(actor, approval.VersionId);
        // Nothing is masked here, so everyone except the signer needs a level they could download freely.
        if (await policies.Download(LevelRules.Of(version)) != DownloadRule.Direct && !await access.Deciding(actor).AnyAsync(a => a.Id == id) && !await access.Signing(actor).AnyAsync(a => a.Id == id))
            throw new Fault("signer_only", "這份文件的定稿沒有遮罩，只有正在簽核的人可以看。你可以使用一般預覽。", 403);
        var content = await objects.Open(version.Zone, file.Key(name));
        audit.Append(new(actor, action, "ok", version.Document.SpaceId, version.DocumentId, version.Id, detail));
        await db.SaveChangesAsync();
        return content;
    }
}
