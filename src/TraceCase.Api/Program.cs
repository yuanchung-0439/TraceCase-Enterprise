using Microsoft.EntityFrameworkCore;
using TraceCase.Api;
using TraceCase.Core;
using TraceCase.Core.Audit;

var builder = WebApplication.CreateBuilder(args);
var database = builder.Configuration.GetConnectionString("Main")
    ?? "Host=127.0.0.1;Database=tracecase;Username=tracecase_app";

builder.Services.AddDbContext<TraceDb>(o => o.UseTraceCase(database));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RequestInfo>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddExceptionHandler<FaultHandler>();
builder.Services.AddProblemDetails();

var app = builder.Build();

if (args is ["migrate"])
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<TraceDb>().Database.MigrateAsync();
    return;
}

app.UseExceptionHandler();
app.Use((http, next) =>
{
    http.RequestServices.GetRequiredService<RequestInfo>().Id = http.TraceIdentifier;
    http.Response.Headers["X-Request-Id"] = http.TraceIdentifier;
    // A cross-site form cannot add a custom header, so this stops forged writes.
    if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
        && http.Request.Headers["X-TraceCase"] != "1")
        throw new Fault("marker_required", "請求來源無法確認，請重新整理頁面後再試。", 403);
    return next();
});

app.MapGet("/health/live", () => Results.Ok());
app.MapGet("/health/ready", async (TraceDb db, CancellationToken stop) =>
    await db.Database.CanConnectAsync(stop) ? Results.Ok() : Results.StatusCode(503));

app.Run();

public partial class Program;
