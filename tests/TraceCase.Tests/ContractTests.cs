using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using TraceCase.Core.Jobs;

namespace TraceCase.Tests;

/// <summary>The Python tests check the same files against the schema, so both sides agree on every field.</summary>
public class ContractTests
{
    static string Folder([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(here, "../../../contracts/examples"));

    [Fact]
    public void Every_example_round_trips_strictly()
    {
        var files = Directory.GetFiles(Folder(), "*.json");
        Assert.Equal(17, files.Length);
        foreach (var file in files)
        {
            var type = Path.GetFileNameWithoutExtension(file) switch
            {
                "fail" => typeof(FailReport),
                "done-preview" => typeof(DoneReport<PreviewResult>),
                "done-render" => typeof(DoneReport<RenderResult>),
                "done-seal" or "done-extend" => typeof(DoneReport<SealResult>),
                "done-verifypersonal" => typeof(DoneReport<PersonalResult>),
                "done-verify" => typeof(DoneReport<VerifyResult>),
                var n when n.StartsWith("done-inspect") => typeof(DoneReport<InspectResult>),
                _ => typeof(JobTicket),
            };
            var text = File.ReadAllText(file);
            var back = JsonSerializer.Serialize(JsonSerializer.Deserialize(text, type, Contract.Json), type, Contract.Json);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(text), JsonNode.Parse(back)), $"{Path.GetFileName(file)}: {back}");
        }
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FailReport>("""{"code":"x","retry":true,"extra":1}""", Contract.Json));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FailReport>("""{"code":"x"}""", Contract.Json));
    }
}
