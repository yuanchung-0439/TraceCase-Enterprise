using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Directory;
using TraceCase.Core.Signing;

namespace TraceCase.Api.Endpoints;

public sealed record ApproveInput(string? Comment = null);
public sealed record ReturnInput(string Comment, int? ToStep = null);
public sealed record TransferInput(Guid PersonId, string Comment);
public sealed record AddInput(Guid PersonId);
public sealed record ReassignInput(Guid PersonId, string Note);
public sealed record DeclineInput(string Comment);
public sealed record CloseInput(string Note);
public sealed record PreviewStep(string Name, StepMode Mode, IReadOnlyList<PersonRef> People, int DueDays);
public sealed record DecisionView(PersonRef Person, PersonRef? OnBehalfOf, Verdict Verdict, string? Comment, DateTimeOffset At, bool Counts);
public sealed record SeatView(Guid Id, PersonRef Person, PersonRef? AddedBy, bool Replaced, bool Approved, bool CanReassign, IReadOnlyList<DecisionView> Decisions);
public sealed record StepView(int Order, string Name, StepMode Mode, IReadOnlyList<SeatView> Seats);
/// <summary>CanRead is false for people who only see the case, such as records staff.</summary>
public sealed record ApprovalView(Guid Id, string Number, ApprovalKind Kind, ApprovalState State, Guid DocumentId, string DocumentName, Guid VersionId, int VersionNumber, string Sha256, bool CanRead,
    PersonRef Requester, string Reason, decimal? Amount, JsonElement? Terms, int CurrentStep, DateTimeOffset? DueAt, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt,
    IReadOnlyList<StepView> Steps, IReadOnlyList<string> Actions, bool CompanySignature, RenditionView? Rendition, string? Problem, IReadOnlyList<SignerView> Signers);
public enum SignerState { Signed, Checking, Turn, Later }
/// <summary>Someone who signs the PDF with their own card. Problem says why the last file was refused.</summary>
public sealed record SignerView(int Order, PersonRef Person, SignerState State, DateTimeOffset? SignedAt, bool TimeStamped, string? Problem, string? ProblemText);
/// <summary>Changes counts the differences from the version in force, or is null when there is none.</summary>
public sealed record RenditionView(int Pages, int? Changes, int Signatures, DateTimeOffset? SignedAt);
public sealed record Submitted(Guid Id);
/// <summary>Written by the engine. Kind is same, removed or added.</summary>
public sealed record DiffView(IReadOnlyList<DiffChange> Changes, bool Truncated);
public sealed record DiffChange(int Page, IReadOnlyList<DiffPart> Parts);
public sealed record DiffPart(string Kind, string Text);

static class ApprovalEndpoints
{
    public static void MapApprovals(this IEndpointRouteBuilder app)
    {
        var cases = app.MapGroup("/api/approvals");
        cases.MapPost("", async (SubmitInput input, ApprovalService approvals, HttpContext http) => new Submitted((await approvals.Submit(http.PersonId(), input)).Id));
        cases.MapGet("/preview-route", async (ApprovalKind kind, Guid versionId, decimal? amount, ApprovalService approvals, TraceDb db, HttpContext http) =>
        {
            var steps = await approvals.Preview(http.PersonId(), kind, versionId, amount);
            var names = await Names(db, steps.SelectMany(s => s.People));
            return steps.Select(s => new PreviewStep(s.Name, s.Mode, [.. s.People.Select(p => names[p])], s.DueDays)).ToList();
        });
        cases.MapGet("/{id:guid}", async (Guid id, ApprovalService approvals, AccessPolicy access, TraceDb db, OrganizationCalendar calendar, HttpContext http) =>
        {
            var a = await approvals.Find(http.PersonId(), id);
            var seats = a.Steps.SelectMany(s => s.Seats).ToList();
            var names = await Names(db, [a.RequesterId, .. a.Signatures.Select(s => s.PersonId), .. seats.Select(s => s.PersonId), .. seats.Select(s => s.AddedById).OfType<Guid>(),
                .. seats.SelectMany(s => s.Decisions).Select(d => d.PersonId), .. seats.SelectMany(s => s.Decisions).Select(d => d.OnBehalfOfId).OfType<Guid>()]);
            var about = await db.Versions.Where(v => v.Id == a.VersionId).Select(v => new { v.Number, v.Document.Name }).SingleAsync();
            var role = await access.RoleOn(http.PersonId(), a.DocumentId);
            return new ApprovalView(a.Id, a.Label(calendar), a.Kind, a.State, a.DocumentId, about.Name, a.VersionId, about.Number, a.Sha256, role is not null,
                names[a.RequesterId], a.Reason, a.Amount, a.Terms?.RootElement, a.CurrentStep, a.DueAt, a.CreatedAt, a.ClosedAt,
                [.. a.Steps.OrderBy(s => s.Order).Select(s => new StepView(s.Order, s.Name, s.Mode, [.. s.Seats.OrderBy(x => x.Id).Select(x =>
                    new SeatView(x.Id, names[x.PersonId], x.AddedById is { } by ? names[by] : null, x.ReplacedById is not null, s.Approved(x), ApprovalService.CanReassign(a, s, x),
                        [.. x.Decisions.OrderBy(d => d.At).Select(d => new DecisionView(names[d.PersonId], d.OnBehalfOfId is { } of ? names[of] : null, d.Verdict, d.Comment, d.At, d.Round == s.Round))]))]))],
                await approvals.Actions(http.Actor(), a), a.CompanySignature,
                a.Rendition is { } r ? new(r.Pages, r.Changes, r.Signatures, r.SignedAt) : null, ApprovalProblem.Text(a.State, a.Problem),
                [.. a.Signatures.OrderBy(s => s.Order).Select(s => new SignerView(s.Order, names[s.PersonId], s.SignedAt is not null ? SignerState.Signed : s.CheckKey is not null ? SignerState.Checking
                    : a.State == ApprovalState.Signing && s == a.NextSigner ? SignerState.Turn : SignerState.Later, s.SignedAt, s.TimeStamped, s.Problem, PersonalSigning.Text(s.Problem)))]);
        });
        cases.MapPost("/{id:guid}/approve", async (Guid id, ApproveInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Approve(http.Actor(), id, input.Comment);
            return Results.NoContent();
        });
        cases.MapPost("/{id:guid}/return", async (Guid id, ReturnInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Return(http.PersonId(), id, input.ToStep, input.Comment);
            return Results.NoContent();
        });
        cases.MapPost("/{id:guid}/withdraw", async (Guid id, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Withdraw(http.PersonId(), id);
            return Results.NoContent();
        });
        cases.MapPost("/{id:guid}/transfer", async (Guid id, TransferInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Transfer(http.PersonId(), id, input.PersonId, input.Comment);
            return Results.NoContent();
        });
        cases.MapPost("/{id:guid}/add", async (Guid id, AddInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.AddSigner(http.PersonId(), id, input.PersonId);
            return Results.NoContent();
        });
        cases.MapGet("/{id:guid}/pages/{number:int}", async (Guid id, int number, RenditionFiles files, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Stream(await files.Page(http.PersonId(), id, number), "image/webp");
        }).Produces(200, contentType: "image/webp");
        cases.MapGet("/{id:guid}/diff", async (Guid id, RenditionFiles files, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Stream(await files.Diff(http.PersonId(), id), "application/json");
        }).Produces<DiffView>();
        cases.MapGet("/{id:guid}/signing-file", async (Guid id, PersonalSigning signing, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var (content, name) = await signing.File(http.PersonId(), id);
            return Results.Stream(content, "application/pdf", name);
        }).Produces(200, contentType: "application/pdf");
        cases.MapPost("/{id:guid}/signature", async (Guid id, PersonalSigning signing, HttpContext http) =>
        {
            await signing.Receive(http.PersonId(), id, await Body(http, (int)SealOutcome.PdfLimit));
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(SealOutcome.PdfLimit));
        cases.MapPost("/{id:guid}/decline", async (Guid id, DeclineInput input, PersonalSigning signing, HttpContext http) =>
        {
            await signing.Decline(http.PersonId(), id, input.Comment);
            return Results.NoContent();
        });
        app.MapPost("/api/admin/approvals/{id:guid}/retry", async (Guid id, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Retry(http.PersonId(), id);
            return Results.NoContent();
        }).RequireDuty(Duty.PlatformAdmin);
        app.MapPost("/api/admin/approvals/{id:guid}/close", async (Guid id, CloseInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.GiveUp(http.PersonId(), id, input.Note);
            return Results.NoContent();
        }).RequireDuty(Duty.PlatformAdmin);
        app.MapPost("/api/admin/seats/{id:guid}/reassign", async (Guid id, ReassignInput input, ApprovalService approvals, HttpContext http) =>
        {
            await approvals.Reassign(http.PersonId(), id, input.PersonId, input.Note);
            return Results.NoContent();
        }).RequireDuty(Duty.Records);
    }

    public static async Task<byte[]> Body(HttpContext http, int limit)
    {
        if (http.Request.ContentLength is not { } size || size <= 0 || size > limit) throw new Fault("bad_file", $"檔案沒有內容，或超過 {limit / 1024 / 1024.0:0.#} MB。", 413);
        var body = new byte[size];
        await http.Request.Body.ReadExactlyAsync(body, http.RequestAborted);
        return body;
    }

    public static async Task<Dictionary<Guid, PersonRef>> Names(TraceDb db, IEnumerable<Guid> people)
    {
        var ids = people.Distinct().ToList();
        return await db.People.Where(p => ids.Contains(p.Id)).Select(p => new PersonRef(p.Id, p.Name)).ToDictionaryAsync(p => p.Id);
    }
}
