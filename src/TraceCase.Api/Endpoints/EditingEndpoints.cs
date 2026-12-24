using TraceCase.Core.Access;
using TraceCase.Core.Editing;

namespace TraceCase.Api.Endpoints;

public sealed record SeatInput(Guid Seat, bool Left = false);

static class EditingEndpoints
{
    public static void MapEditing(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/documents/{id:guid}/checkout", async (Guid id, CheckOutService checkOuts, HttpContext http) =>
        {
            await checkOuts.Take(http.PersonId(), id);
            return Results.NoContent();
        });
        app.MapDelete("/api/documents/{id:guid}/checkout", async (Guid id, CheckOutService checkOuts, HttpContext http) =>
        {
            await checkOuts.Release(http.PersonId(), id);
            return Results.NoContent();
        });
        // Starts, joins, or gets a new token before the old one ends.
        app.MapPost("/api/documents/{id:guid}/edit", (Guid id, EditingService editing, HttpContext http) => editing.Join(http.PersonId(), http.Actor().SessionId, id));
        app.MapGet("/api/documents/{id:guid}/editors", async (Guid id, AccessPolicy access, EditingService editing, HttpContext http) =>
        {
            await access.Demand(http.PersonId(), id, DocAction.Edit);
            return await editing.Current(http.PersonId(), id);
        });
        app.MapPost("/api/documents/{id:guid}/editors", async (Guid id, SeatInput input, EditingService editing, HttpContext http) =>
        {
            await editing.Seen(http.PersonId(), id, input.Seat, input.Left);
            return await editing.Current(http.PersonId(), id);
        });
        app.MapGet("/api/working", (EditingService editing, HttpContext http) => editing.Working(http.PersonId()));
        app.MapDelete("/api/documents/{id:guid}/edit", async (Guid id, EditingService editing, HttpContext http) =>
        {
            await editing.GiveUp(http.PersonId(), id);
            return Results.NoContent();
        });
    }
}
