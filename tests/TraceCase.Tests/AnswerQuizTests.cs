using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using TraceCase.Core.Documents;
using TraceCase.Core.Search;

namespace TraceCase.Tests;

/// <summary>Twenty questions about made-up policies. scripts/ask_check.sh runs this with and without a real model and prints every answer.</summary>
public class AnswerQuizTests(Fixture fixture) : PipelineTest(fixture)
{
    static readonly string? Model = Environment.GetEnvironmentVariable("ASK_MODEL");

    protected override void Configure(IWebHostBuilder builder)
    {
        if (Model is null) return;
        builder.UseSetting("Model:Url", Environment.GetEnvironmentVariable("ASK_URL") ?? "http://127.0.0.1:11434");
        builder.UseSetting("Model:Name", Model);
    }

    [Fact]
    public async Task Questions_in_the_words_of_the_document_are_answered()
    {
        using var quiz = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Here(), "../questions.json")));
        var others = 0;
        await using (var db = Db())
        {
            foreach (var item in quiz.RootElement.GetProperty("documents").EnumerateArray())
            {
                var document = World.File(db, World.FinanceSpace, item.GetProperty("name").GetString()!, Ids["member"]);
                var version = db.Versions.Local.Single(v => v.DocumentId == document.Id);
                var pages = item.GetProperty("pages").EnumerateArray().Select(p => p.GetString()!).ToArray();
                version.PreviewPages = pages.Length;
                for (var i = 0; i < pages.Length; i++) db.Add(Passage.Of(version.Id, i + 1, pages[i]));
            }
            // The other pages of a real library, which make it harder to find the right one.
            if (Environment.GetEnvironmentVariable("ASK_LIBRARY") is { } library)
                foreach (var file in Directory.EnumerateFiles(library, "*.md", SearchOption.AllDirectories))
                {
                    var pages = (await File.ReadAllTextAsync(file)).Chunk(1500).Take(100).Select(c => new string(c)).ToArray();
                    var document = World.File(db, World.FinanceSpace, $"{others} {Path.GetFileName(file)}", Ids["member"]);
                    var version = db.Versions.Local.Single(v => v.DocumentId == document.Id);
                    version.PreviewPages = pages.Length;
                    others += pages.Length;
                    for (var i = 0; i < pages.Length; i++) db.Add(Passage.Of(version.Id, i + 1, pages[i]));
                }
            await db.SaveChangesAsync();
        }
        var (right, plain) = (0, 0);
        List<string> lines = [];
        foreach (var item in quiz.RootElement.GetProperty("questions").EnumerateArray())
        {
            // Straight to the service, past the limit of ten a minute.
            await using var scope = Main.Services.CreateAsyncScope();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var answer = await scope.ServiceProvider.GetRequiredService<AnswerService>().Ask(Ids["viewer"], item.GetProperty("ask").GetString(), null);
            var good = answer.Citations.Any(c => c.Quote.Contains(Terms.Clean(item.GetProperty("expect").GetString()!)));
            if (good) right++;
            if (good && !item.TryGetProperty("reworded", out _)) plain++;
            lines.Add($"{(good ? "o" : "x")} {clock.ElapsedMilliseconds,5} ms {answer.Mode,-12} {item.GetProperty("ask").GetString()} -> {string.Join(" | ", answer.Citations.Select(c => c.Quote))}");
        }
        lines.Add($"{Model ?? "extract"}: {right} of 20 among {others} other pages, {plain} of the 12 in the document's own words");
        if (Environment.GetEnvironmentVariable("ASK_REPORT") is { } report) await File.WriteAllLinesAsync(report, lines);
        Assert.True(plain >= 11, string.Join('\n', lines));
    }

    static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
