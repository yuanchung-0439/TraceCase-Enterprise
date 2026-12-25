using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using TraceCase.Core.Directory;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Notices;

namespace TraceCase.Api.Endpoints;

/// <summary>For the online editor only, on its own port. A token opens the one file that is being edited and nothing else.</summary>
static class WopiEndpoints
{
    const string Time = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static void MapWopi(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/wopi/files/{id:guid}").ExcludeFromDescription().AllowAnonymous();
        files.MapGet("", async (Guid id, EditingService editing, PublicAddress address, OrganizationCalendar calendar, HttpContext http) =>
        {
            var (session, document, version, person) = await editing.Find(Token(http), id);
            var sensitive = LevelRules.Of(version) >= Level.L3;
            var answer = new Dictionary<string, object>
            {
                ["BaseFileName"] = document.Name, ["Size"] = session.WorkingKey is null ? version.Size : session.WorkingSize, ["LastModifiedTime"] = Text(session.SavedAt),
                ["OwnerId"] = document.SpaceId, ["UserId"] = person.Id, ["UserFriendlyName"] = person.Name, ["UserCanWrite"] = true, ["PostMessageOrigin"] = address.Url,
                ["DisablePrint"] = true, ["HidePrintOption"] = true, ["DisableExport"] = true, ["HideExportOption"] = true, ["UserCanNotWriteRelative"] = true,
                ["EnableInsertRemoteImage"] = false, ["DisableCopy"] = sensitive,
            };
            if (sensitive) answer["WatermarkText"] = $"{person.Name} {document.Id.ToString("n")[^8..]} {calendar.Local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
            // These names are part of the protocol, so no naming rule may touch them.
            return Results.Json(answer, System.Text.Json.JsonSerializerOptions.Default);
        });
        files.MapGet("/contents", async (Guid id, EditingService editing, HttpContext http) =>
            Results.Stream(await editing.Content(Token(http), id, http.RequestAborted)));
        files.MapPost("/contents", async (Guid id, EditingService editing, HttpContext http) =>
        {
            var headers = http.Request.Headers;
            DateTimeOffset? known = DateTimeOffset.TryParse(headers["X-COOL-WOPI-Timestamp"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
            var saved = await editing.Save(Token(http), id, http.Request.Body, known, headers["X-COOL-WOPI-IsModifiedByUser"] != "false", headers["X-COOL-WOPI-IsExitSave"] == "true", http.RequestAborted);
            return Results.Json(new Dictionary<string, string> { ["LastModifiedTime"] = Text(saved) }, System.Text.Json.JsonSerializerOptions.Default);
        }).WithMetadata(new RequestSizeLimitAttribute(EditingService.MaxSize));
    }

    static string Text(DateTimeOffset at) => at.UtcDateTime.ToString(Time, CultureInfo.InvariantCulture);

    static string Token(HttpContext http) => http.Request.Headers.Authorization.ToString() is var given && given.StartsWith("Bearer ", StringComparison.Ordinal) && given.Length > 7
        ? given["Bearer ".Length..] : http.Request.Query["access_token"].ToString();
}
