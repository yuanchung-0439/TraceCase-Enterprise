using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TraceCase.Core.Storage;
using Microsoft.EntityFrameworkCore.Design;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Npgsql;
using TraceCase.Core.Access;
using TraceCase.Core.Approvals;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;
using TraceCase.Core.Discussion;
using TraceCase.Core.Documents;
using TraceCase.Core.Editing;
using TraceCase.Core.Governance;
using TraceCase.Core.Jobs;
using TraceCase.Core.Notices;
using TraceCase.Core.Search;
using TraceCase.Core.Sharing;
using TraceCase.Core.Security;
using TraceCase.Core.Signing;
using TraceCase.Core.Spaces;

namespace TraceCase.Core;

public sealed class TraceDb(DbContextOptions<TraceDb> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Person> People => Set<Person>();
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Position> Positions => Set<Position>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<SignInAttempt> SignInAttempts => Set<SignInAttempt>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<Space> Spaces => Set<Space>();
    public DbSet<Folder> Folders => Set<Folder>();
    public DbSet<Grant> Grants => Set<Grant>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<Documents.Version> Versions => Set<Documents.Version>();
    public DbSet<VersionEditor> VersionEditors => Set<VersionEditor>();
    public DbSet<Passage> Passages => Set<Passage>();
    public DbSet<Upload> Uploads => Set<Upload>();
    public DbSet<UploadPart> UploadParts => Set<UploadPart>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<CheckOut> CheckOuts => Set<CheckOut>();
    public DbSet<EditSession> EditSessions => Set<EditSession>();
    public DbSet<EditSeat> EditSeats => Set<EditSeat>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Approval> Approvals => Set<Approval>();
    public DbSet<ApprovalStep> ApprovalSteps => Set<ApprovalStep>();
    public DbSet<Seat> Seats => Set<Seat>();
    public DbSet<Decision> Decisions => Set<Decision>();
    public DbSet<ExternalLink> ExternalLinks => Set<ExternalLink>();
    public DbSet<DownloadPass> DownloadPasses => Set<DownloadPass>();
    public DbSet<BackupRun> BackupRuns => Set<BackupRun>();
    public DbSet<Rendition> Renditions => Set<Rendition>();
    public DbSet<PersonCertificate> PersonCertificates => Set<PersonCertificate>();
    public DbSet<PersonalSignature> PersonalSignatures => Set<PersonalSignature>();
    public DbSet<Route> Routes => Set<Route>();
    public DbSet<Notice> Notices => Set<Notice>();
    public DbSet<Delegation> Delegations => Set<Delegation>();
    public DbSet<LegalHold> LegalHolds => Set<LegalHold>();
    public DbSet<HeldDocument> HeldDocuments => Set<HeldDocument>();
    public DbSet<AuditLink> AuditLinks => Set<AuditLink>();
    public DbSet<AuditSeal> AuditSeals => Set<AuditSeal>();
    public DbSet<AuditExportState> AuditExportStates => Set<AuditExportState>();
    public DbSet<SecurityCase> SecurityCases => Set<SecurityCase>();
    public DbSet<CaseNote> CaseNotes => Set<CaseNote>();
    public DbSet<LevelPolicy> LevelPolicies => Set<LevelPolicy>();
    public DbSet<AccountChange> AccountChanges => Set<AccountChange>();
    public DbSet<Handover> Handovers => Set<Handover>();
    public DbSet<DestructionCertificate> DestructionCertificates => Set<DestructionCertificate>();

    static readonly JsonSerializerOptions StepJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<AuditEvent>(e =>
        {
            e.HasIndex(x => new { x.DocumentId, x.Id });
            e.HasIndex(x => x.At);
            e.HasIndex(x => new { x.ActorId, x.At });
        });
        model.Entity<Person>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasIndex(x => x.Login).IsUnique();
            e.HasIndex(x => new { x.Issuer, x.Subject }).IsUnique();
            e.HasMany(x => x.Positions).WithOne().HasForeignKey(x => x.PersonId);
        });
        model.Entity<AccountChange>(e =>
        {
            e.HasIndex(x => x.PersonId).IsUnique().HasFilter($"state = {(int)AccountChangeState.Waiting}");
            e.HasOne(x => x.Person).WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Department>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne<Department>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Position>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>();
            e.HasOne(x => x.Department).WithMany().OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<SignInAttempt>().HasKey(x => x.Login);
        model.Entity<Space>(e =>
        {
            e.HasIndex(x => x.DepartmentId).IsUnique();
            e.HasIndex(x => x.OwnerId).IsUnique();
            e.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Folder>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasOne<Space>().WithMany().HasForeignKey(x => x.SpaceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Folder>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ParentId);
        });
        model.Entity<Grant>(e =>
        {
            e.HasIndex(x => new { x.SpaceId, x.FolderId, x.DocumentId, x.Kind, x.PrincipalId }).IsUnique().AreNullsDistinct(false);
            e.HasIndex(x => x.PrincipalId);
            e.HasIndex(x => x.DocumentId);
            e.HasOne<Space>().WithMany().HasForeignKey(x => x.SpaceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Document>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasIndex(x => new { x.UpdatedAt, x.Id }).IsDescending();
            e.HasIndex(x => new { x.SpaceId, x.FolderId, x.UpdatedAt, x.Id }).IsDescending(false, false, true, true);
            e.HasIndex(x => x.ResponsibleId);
            e.HasOne<Space>().WithMany().HasForeignKey(x => x.SpaceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Folder>().WithMany().HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.ResponsibleId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<DocumentType>().WithMany().HasForeignKey(x => x.TypeId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<DocumentType>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.HasData(
                new DocumentType { Id = new("0193f000-0000-7000-8000-000000000001"), Name = "制度", Signature = SignatureLevel.S2 },
                new DocumentType { Id = new("0193f000-0000-7000-8000-000000000002"), Name = "公告", Signature = SignatureLevel.S2 },
                new DocumentType { Id = new("0193f000-0000-7000-8000-000000000003"), Name = "內部表單", Signature = SignatureLevel.S1 });
        });
        model.Entity<Documents.Version>(e =>
        {
            e.HasIndex(x => new { x.DocumentId, x.Number }).IsUnique();
            e.HasIndex(x => x.UploadedById);
            e.HasOne(x => x.Document).WithMany().OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.UploadedById).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<LegalHold>(e =>
        {
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.ReleasedById).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<HeldDocument>(e =>
        {
            e.HasKey(x => new { x.HoldId, x.DocumentId });
            e.HasIndex(x => x.DocumentId);
            e.HasOne(x => x.Hold).WithMany().HasForeignKey(x => x.HoldId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<AuditLink>(e =>
        {
            e.HasKey(x => x.Position);
            e.Property(x => x.Position).ValueGeneratedNever();
            e.HasIndex(x => x.EventId).IsUnique();
        });
        model.Entity<AuditSeal>().HasKey(x => x.Day);
        model.Entity<AuditExportState>().Property(x => x.Id).ValueGeneratedNever();
        model.Entity<SecurityCase>(e =>
        {
            e.Property(x => x.Number).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.Number).IsUnique();
            e.HasIndex(x => x.OpenedAt);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.SubjectId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<CaseNote>(e =>
        {
            e.HasIndex(x => x.CaseId);
            e.HasOne<SecurityCase>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<LevelPolicy>(e =>
        {
            e.HasKey(x => x.Revision);
            e.Property(x => x.Revision).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.State).IsUnique().HasFilter($"state in ({(int)PolicyState.Proposed}, {(int)PolicyState.Active})");
            e.Property(x => x.Terms).HasColumnType("jsonb").HasConversion(x => JsonSerializer.Serialize(x, StepJson), x => JsonSerializer.Deserialize<PolicyTerms>(x, StepJson)!);
        });
        model.Entity<Handover>(e =>
        {
            e.HasIndex(x => new { x.PersonId, x.Kind, x.DepartmentId }).IsUnique().AreNullsDistinct(false).HasFilter("done_at is null");
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<DestructionCertificate>(e =>
        {
            e.HasIndex(x => x.DocumentId).IsUnique();
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Approval>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Passage>(e =>
        {
            e.HasKey(x => new { x.VersionId, x.Page });
            e.HasIndex(x => x.Terms).HasMethod("gin");
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Upload>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            e.HasMany(x => x.Parts).WithOne().HasForeignKey(x => x.UploadId);
        });
        model.Entity<UploadPart>().HasKey(x => new { x.UploadId, x.Number });
        model.Entity<Comment>(e =>
        {
            e.HasIndex(x => new { x.DocumentId, x.Id });
            e.HasIndex(x => x.AssigneeId).HasFilter("done_at is null");
            e.HasIndex(x => x.DueOn).HasFilter("assignee_id is not null and done_at is null and reminded_at is null");
            e.HasIndex(x => x.AuthorId);
            e.HasOne(x => x.Document).WithMany().OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Version).WithMany().OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Comment>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.AssigneeId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<CheckOut>(e =>
        {
            e.HasKey(x => x.DocumentId);
            e.HasIndex(x => x.PersonId);
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<VersionEditor>(e =>
        {
            e.HasKey(x => new { x.VersionId, x.PersonId });
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<EditSession>(e =>
        {
            e.HasIndex(x => x.DocumentId).IsUnique().HasFilter($"state <> {(int)EditState.Done}");
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.BaseVersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<EditSeat>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.SessionId);
            e.HasOne<EditSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Job>(e =>
        {
            e.HasIndex(x => new { x.State, x.Kind, x.AvailableAt });
            // Waiting or running. Finds the next job of a kind at once, however many wait.
            e.HasIndex(x => new { x.Kind, x.Bulk, x.AvailableAt }).HasFilter("state in (0, 1)");
            e.HasIndex(x => x.VersionId);
            e.HasOne(x => x.Version).WithMany().OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Approval>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<ExternalLink>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.ApprovalId).IsUnique();
            e.HasOne<Approval>().WithOne().HasForeignKey<ExternalLink>(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Version).WithMany().OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<DownloadPass>(e =>
        {
            e.HasKey(x => x.ApprovalId);
            e.HasIndex(x => new { x.PersonId, x.VersionId });
            e.HasOne<Approval>().WithOne().HasForeignKey<DownloadPass>(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Rendition>(e =>
        {
            e.HasIndex(x => x.VersionId);
            e.HasIndex(x => x.TriedAt).HasFilter("signed_at is not null and long_term_at is null");
            e.HasOne<Approval>().WithOne(x => x.Rendition).HasForeignKey<Rendition>(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<PersonCertificate>(e =>
        {
            e.HasKey(x => x.PersonId);
            e.HasIndex(x => x.Thumbprint).IsUnique();
            e.HasOne<Person>().WithOne().HasForeignKey<PersonCertificate>(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<PersonalSignature>(e =>
        {
            e.HasIndex(x => new { x.ApprovalId, x.Order }).IsUnique();
            e.HasIndex(x => x.PersonId);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Approval>(e =>
        {
            e.HasMany(x => x.Signatures).WithOne().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.NextSigner);
            e.Property(x => x.Number).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.DocumentId);
            e.HasIndex(x => new { x.RequesterId, x.Id });
            e.HasIndex(x => x.State);
            e.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Documents.Version>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.RequesterId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Steps).WithOne().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.Current);
        });
        model.Entity<ApprovalStep>(e =>
        {
            e.HasIndex(x => new { x.ApprovalId, x.Order }).IsUnique();
            e.HasMany(x => x.Seats).WithOne().HasForeignKey(x => x.StepId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.Active);
            e.Ignore(x => x.Complete);
        });
        model.Entity<Seat>(e =>
        {
            e.HasIndex(x => x.PersonId);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Decisions).WithOne().HasForeignKey(x => x.SeatId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Decision>(e =>
        {
            e.HasIndex(x => x.PersonId);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Notice>(e =>
        {
            e.HasIndex(x => new { x.PersonId, x.Id });
            e.HasIndex(x => x.At).HasFilter("mailed_at is null and read_at is null");
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Approval>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Delegation>(e =>
        {
            e.HasIndex(x => x.DelegateId);
            e.HasIndex(x => x.PersonId);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Person>().WithMany().HasForeignKey(x => x.DelegateId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<Route>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasIndex(x => new { x.Kind, x.TypeId, x.Level }).IsUnique().AreNullsDistinct(false);
            e.HasOne<DocumentType>().WithMany().HasForeignKey(x => x.TypeId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Steps).HasColumnType("jsonb").HasConversion(
                x => JsonSerializer.Serialize(x, StepJson), x => JsonSerializer.Deserialize<RouteStep[]>(x, StepJson)!,
                new ValueComparer<RouteStep[]>((a, b) => a!.SequenceEqual(b!), x => x.Length, x => x.ToArray()));
            RouteStep manager = new("直屬主管", StepMode.Any, Who.RequesterManager), department = new("部門主管", StepMode.Any, Who.DepartmentManager),
                auditor = new("稽核", StepMode.Any, Who.Duty, Duty: Duty.Audit), security = new("資安", StepMode.Any, Who.Duty, Duty: Duty.Security), records = new("文管", StepMode.Any, Who.Duty, Duty: Duty.Records);
            Guid Type(int n) => new($"0193f000-0000-7000-8000-00000000000{n}");
            Guid Id(int n) => new($"0193f000-0000-7000-8000-00000000010{n}");
            e.HasData(
                new Route { Id = Id(1), Kind = ApprovalKind.Publish, TypeId = Type(1), Steps = [manager, auditor] },
                new Route { Id = Id(2), Kind = ApprovalKind.Publish, TypeId = Type(2), Steps = [manager] },
                new Route { Id = Id(3), Kind = ApprovalKind.Publish, TypeId = Type(3), Steps = [manager] },
                new Route { Id = Id(4), Kind = ApprovalKind.Download, Steps = [manager] },
                new Route { Id = Id(5), Kind = ApprovalKind.LowerLevel, Steps = [manager, security] },
                new Route { Id = Id(6), Kind = ApprovalKind.External, Level = Level.L2, Steps = [department] },
                new Route { Id = Id(7), Kind = ApprovalKind.External, Level = Level.L3, Steps = [department, security] },
                new Route { Id = Id(8), Kind = ApprovalKind.Destroy, Steps = [records] });
        });
    }
}

public static class TraceDbSetup
{
    public static DbContextOptionsBuilder UseTraceCase(this DbContextOptionsBuilder options, string url) =>
        // Compiling a query costs 150 ms here and none of them runs long enough to win it back.
        // The default price of a random read is that of a spinning disk. With it the database reads all versions to find those of 40,000 documents.
        options.UseNpgsql(new NpgsqlConnectionStringBuilder(url) { Options = "-c jit=off -c random_page_cost=1.1" }.ConnectionString).UseSnakeCaseNamingConvention();

    public static DbContextOptionsBuilder<T> UseTraceCase<T>(this DbContextOptionsBuilder<T> options, string url)
        where T : DbContext
    {
        UseTraceCase((DbContextOptionsBuilder)options, url);
        return options;
    }
}

/// <summary>Lets dotnet-ef build migrations without starting the API.</summary>
sealed class DesignTimeDb : IDesignTimeDbContextFactory<TraceDb>
{
    public TraceDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<TraceDb>().UseTraceCase("Host=design-time").Options);
}
