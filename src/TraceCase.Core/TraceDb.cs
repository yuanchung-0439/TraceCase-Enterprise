using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TraceCase.Core.Audit;
using TraceCase.Core.Directory;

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

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<AuditEvent>(e =>
        {
            e.HasIndex(x => new { x.DocumentId, x.Id });
            e.HasIndex(x => x.At);
        });
        model.Entity<Person>(e =>
        {
            e.Property(x => x.Revision).IsRowVersion();
            e.HasIndex(x => x.Login).IsUnique();
            e.HasIndex(x => new { x.Issuer, x.Subject }).IsUnique();
            e.HasMany(x => x.Positions).WithOne().HasForeignKey(x => x.PersonId);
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
    }
}

public static class TraceDbSetup
{
    public static DbContextOptionsBuilder UseTraceCase(this DbContextOptionsBuilder options, string url) =>
        options.UseNpgsql(url).UseSnakeCaseNamingConvention();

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
