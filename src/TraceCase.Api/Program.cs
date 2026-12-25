using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TraceCase.Api;
using TraceCase.Api.Endpoints;
using TraceCase.Core;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Discussion;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Import;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Search;
using TraceCase.Core.Security;
using TraceCase.Core.Sharing;
using TraceCase.Core.Signing;
using TraceCase.Core.Spaces;
using TraceCase.Core.Storage;

var builder = WebApplication.CreateBuilder(args);

// Read lazily so tests and deployments can override it after this line.
static string Database(IServiceProvider services) =>
    services.GetRequiredService<IConfiguration>().GetConnectionString("Main") ?? "Host=127.0.0.1;Database=tracecase;Username=tracecase_app";
builder.Services.AddDbContext<TraceDb>((services, o) => o.UseTraceCase(Database(services)));
builder.Services.AddDataProtection().SetApplicationName("TraceCase").PersistKeysToDbContext<TraceDb>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RequestInfo>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<SignIn>();
builder.Services.AddScoped<Organization>();
builder.Services.AddSingleton(services => new OrganizationCalendar(services.GetRequiredService<TimeProvider>(),
    TimeZoneInfo.FindSystemTimeZoneById(services.GetRequiredService<IConfiguration>()["TimeZone"] ?? "Asia/Taipei")));
builder.Services.AddScoped<AccessPolicy>();
builder.Services.AddScoped<SpaceService>();
builder.Services.AddSingleton<ObjectStore>();
builder.Services.AddSingleton(services => services.GetRequiredService<IConfiguration>().GetSection("Policy").Get<Policy>() ?? new());
builder.Services.AddScoped<JobQueue>();
builder.Services.AddScoped<InspectionOutcome>();
builder.Services.AddScoped<JobRunner>();
if (builder.Configuration.GetValue("Runner:Enabled", true)) builder.Services.AddHostedService<InternalRunner>();
builder.Services.AddScoped<UploadService>();
builder.Services.AddScoped<CheckOutService>();
builder.Services.AddScoped<DocumentService>();
builder.Services.AddScoped<DocumentTypes>();
builder.Services.AddScoped<EditingService>();
builder.Services.AddScoped<EditOutcome>();
builder.Services.AddHttpClient<EditorClient>(c => c.Timeout = TimeSpan.FromSeconds(5)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
builder.Services.AddScoped<CommentService>();
builder.Services.AddScoped<SearchService>();
builder.Services.AddScoped<AnswerService>();
builder.Services.AddSingleton<QuestionLimit>();
// Document text goes to the configured address only, never through a proxy or to where a redirect points.
builder.Services.AddHttpClient<ModelClient>(c => c.Timeout = TimeSpan.FromSeconds(20)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
builder.Services.AddScoped<RouteResolver>();
builder.Services.AddScoped<Routes>();
builder.Services.AddScoped<Delegations>();
builder.Services.AddScoped<ApprovalService>();
builder.Services.AddSingleton(services => new SignatureKeys(services.GetRequiredService<IConfiguration>()["Signing:Pkcs12Path"], services.GetRequiredService<IConfiguration>()["Signing:Pkcs12Password"]));
builder.Services.AddHttpClient<TimestampClient>(c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<Publishing>();
builder.Services.AddScoped<Relocation>();
builder.Services.AddScoped<CompanySigner>();
builder.Services.AddSingleton<Roots>();
// The addresses stand in certificates, so a redirect must not lead somewhere else.
builder.Services.AddHttpClient<RevocationLists>(RevocationLists.Configure).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<PersonCertificates>();
builder.Services.AddScoped<PersonalSigning>();
builder.Services.AddScoped<LongTerm>();
builder.Services.AddScoped<SealOutcome>();
builder.Services.AddScoped<RenditionFiles>();
builder.Services.AddScoped<IApprovalOutcome, PublishOutcome>();
builder.Services.AddScoped<IApprovalOutcome, DownloadOutcome>();
builder.Services.AddScoped<IApprovalOutcome, LowerLevelOutcome>();
builder.Services.AddScoped<IApprovalOutcome, ExternalOutcome>();
builder.Services.AddScoped<ExternalLinkService>();
builder.Services.AddScoped<HoldService>();
builder.Services.AddScoped<Handovers>();
builder.Services.AddScoped<Reviews>();
builder.Services.AddScoped<SecurityCases>();
builder.Services.AddScoped<AuditChain>();
builder.Services.AddHttpClient<AuditExport>(c => c.Timeout = TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<LevelPolicies>();
builder.Services.AddScoped<Alerts>();
builder.Services.AddScoped<Destruction>();
builder.Services.AddScoped<DestroyOutcome>();
builder.Services.AddScoped<IApprovalOutcome>(services => services.GetRequiredService<DestroyOutcome>());
builder.Services.AddScoped<Archiving>();
builder.Services.AddScoped<Overdue>();
builder.Services.AddScoped<Inbox>();
builder.Services.AddScoped<Notifier>();
builder.Services.AddScoped<Importer>();
builder.Services.AddScoped<ImportCheck>();
builder.Services.AddScoped<Backup>();
builder.Services.AddSingleton(services => new NoticeFeed(Database(services), services.GetRequiredService<ILogger<NoticeFeed>>()));
builder.Services.AddSingleton(services => services.GetRequiredService<IConfiguration>().GetSection("Mail").Get<MailSettings>() ?? new());
builder.Services.AddSingleton(services => new PublicAddress((services.GetRequiredService<IConfiguration>()["PublicUrl"] ?? "https://localhost:8096").TrimEnd('/')));
builder.Services.AddScoped<MailOutbox>();
builder.Services.AddExceptionHandler<FaultHandler>();
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    o.SerializerOptions.RespectNullableAnnotations = true;
    o.SerializerOptions.RespectRequiredConstructorParameters = true;
});
// Only read at build time. The running service does not publish it.
builder.Services.AddOpenApi(o => o.AddSchemaTransformer((schema, _, _) =>
{
    // Each nullable use says so itself, so the shared enum must not allow null everywhere.
    if (schema.Enum?.Any(v => v is null || v.GetValueKind() == JsonValueKind.Null) == true)
        schema.Enum = [.. schema.Enum.Where(v => v is not null && v.GetValueKind() != JsonValueKind.Null)];
    return Task.CompletedTask;
}));
builder.AddPlatformAccess();
builder.AddOutside();
// The build starts this program once to write contracts/openapi.json. Background work needs a database, and there is none.
if (Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider") builder.Services.RemoveAll<IHostedService>();

var app = builder.Build();
if (Commands.Knows(args))
{
    await using var scope = app.Services.CreateAsyncScope();
    return await Commands.Run(args, scope.ServiceProvider);
}

app.UseTrustedProxy();
app.UseExceptionHandler();
app.UsePortSeparation();
app.UseRateLimiter();
app.Use((http, next) =>
{
    http.RequestServices.GetRequiredService<RequestInfo>().Id = http.TraceIdentifier;
    http.Response.Headers["X-Request-Id"] = http.TraceIdentifier;
    // A cross-site form cannot add a custom header, so this stops forged writes. People outside have no session to misuse.
    if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
        && http.Request.Headers["X-TraceCase"] != "1" && !http.Request.Path.StartsWithSegments("/internal") && !http.Request.Path.StartsWithSegments("/wopi") && !http.Request.Path.StartsWithSegments(ExternalEndpoints.Prefix))
        throw new Fault("marker_required", "請求來源無法確認，請重新整理頁面後再試。", 403);
    return next();
});
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = file => Pages.Headers(file.Context.Response) });
app.UseAuthentication();
app.UseAuthorization();
app.Use((http, next) =>
{
    var path = http.Request.Path;
    if (http.Items[typeof(Actor)] is Actor { PasswordTemporary: true }
        && path != AuthEndpoints.PasswordPath && path != AuthEndpoints.LogoutPath && path != AuthEndpoints.MePath
        && path.StartsWithSegments("/api"))
        throw new Fault("password_change_required", "請先將臨時密碼改成自己的密碼。", 403);
    return next();
});

app.MapGet("/health/live", () => Results.Ok()).AllowAnonymous();
app.MapGet("/health/ready", async (TraceDb db, CancellationToken stop) =>
    await db.Database.CanConnectAsync(stop) ? Results.Ok() : Results.StatusCode(503)).AllowAnonymous();
app.MapAuth();
app.MapAdmin();
app.MapSpaces();
app.MapUploads();
app.MapDocuments();
app.MapEditing();
app.MapWopi();
app.MapComments();
app.MapSearch();
app.MapDownloads();
app.MapApprovals();
app.MapExternal();
app.MapRoutes();
app.MapNotices();
app.MapGovernance();
app.MapSecurity();
app.MapInternal();
app.MapPages();

app.Run();
return 0;

public partial class Program;
