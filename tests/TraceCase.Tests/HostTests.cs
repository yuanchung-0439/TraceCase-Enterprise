using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TraceCase.Tests;

public class HostTests(Fixture fixture) : ApiTest(fixture)
{
    [Fact]
    public async Task Ready_reports_the_database()
    {
        Assert.Equal(HttpStatusCode.OK, (await Browser(Api()).GetAsync("/health/ready")).StatusCode);
        var broken = Browser(Api("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await broken.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await broken.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task Writes_without_the_marker_header_are_refused_as_problem_details()
    {
        var client = Api().CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("marker_required", body.GetProperty("code").GetString());
        Assert.NotEmpty(body.GetProperty("detail").GetString()!);
    }
}
