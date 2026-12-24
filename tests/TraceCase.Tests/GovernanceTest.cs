using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Documents;

namespace TraceCase.Tests;

/// <summary>Documents that have already lived for a while. "admin" is the records officer, "boss" manages finance.</summary>
public abstract class GovernanceTest(Fixture fixture) : ApprovalTest(fixture)
{
    /// <summary>In force since a day, and perhaps retired on another. Days count from today.</summary>
    protected async Task<(Guid Document, Guid Version)> Published(DocumentType type, int effective = -400, int? retired = null, string owner = "member")
    {
        var (document, version) = await Draft(type, owner);
        await using var db = Db();
        await db.Versions.Where(v => v.Id == version).ExecuteUpdateAsync(v => v
            .SetProperty(x => x.Stage, retired is null ? Stage.Effective : Stage.Retired)
            .SetProperty(x => x.EffectiveOn, Today.AddDays(effective)).SetProperty(x => x.RetiredOn, retired == null ? null : Today.AddDays(retired.Value)));
        return (document, version);
    }

    protected async Task Rule(DocumentType type, int? years, string from = "Retired", int? reviewMonths = null) =>
        await Json(await (await As("admin")).PatchAsJsonAsync($"/api/admin/document-types/{type.Id}",
            new { name = type.Name, signature = "S1", active = true, retentionYears = years, retentionFrom = from, reviewMonths }));

    protected async Task<HttpResponseMessage> TryPost(string who, string path, object? body = null) => await (await As(who)).PostAsJsonAsync(path, body ?? new { });

    protected async Task<Guid> Hold(params Guid[] documents)
    {
        var id = (await Json(await TryPost("admin", "/api/records/holds", new { name = "採購爭議", reason = "訴訟進行中" }))).GetProperty("id").GetGuid();
        if (documents.Length > 0) await Ok(TryPost("admin", $"/api/records/holds/{id}/documents", new { documentIds = documents }));
        return id;
    }

    protected async Task<HttpResponseMessage> Delete(string who, Guid document) => await (await As(who)).DeleteAsync($"/api/documents/{document}");
}
