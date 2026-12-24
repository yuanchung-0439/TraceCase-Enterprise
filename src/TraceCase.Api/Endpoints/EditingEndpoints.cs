using TraceCase.Core.Editing;

namespace TraceCase.Api.Endpoints;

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
    }
}
