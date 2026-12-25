using System.Threading.RateLimiting;
using TraceCase.Core;
using TraceCase.Core.Search;

namespace TraceCase.Api.Endpoints;

public sealed record QuestionInput(string? Question, Guid? DocumentId = null);

/// <summary>Ten questions a minute for each person. shortcut: counted on each server, so two servers allow twenty.</summary>
sealed class QuestionLimit : IDisposable
{
    readonly PartitionedRateLimiter<Guid> limit = PartitionedRateLimiter.Create<Guid, Guid>(person =>
        RateLimitPartition.GetFixedWindowLimiter(person, _ => new() { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));

    public void Take(Guid person)
    {
        using var lease = limit.AttemptAcquire(person);
        if (!lease.IsAcquired) throw new Fault("too_many_questions", "問題問得太快了，請一分鐘後再試。", 429);
    }

    public void Dispose() => limit.Dispose();
}

static class SearchEndpoints
{
    public static void MapSearch(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/search", (string q, Guid? spaceId, Guid? typeId, string? extension, Guid? responsibleId, DateOnly? from, DateOnly? to, bool? shared, string? cursor, SearchService search, HttpContext http) =>
            search.Find(http.PersonId(), new(q, spaceId, typeId, extension, responsibleId, from, to, shared ?? false, cursor), http.RequestAborted));
        app.MapPost("/api/search/ask", (QuestionInput input, AnswerService answers, QuestionLimit limit, HttpContext http) =>
        {
            limit.Take(http.PersonId());
            return answers.Ask(http.PersonId(), input.Question, input.DocumentId, http.RequestAborted);
        });
    }
}
