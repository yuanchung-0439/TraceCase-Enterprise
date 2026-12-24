using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TraceCase.Core.Audit;

namespace TraceCase.Core;

public sealed class TraceDb(DbContextOptions<TraceDb> options) : DbContext(options)
{
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<AuditEvent>(e =>
        {
            e.HasIndex(x => new { x.DocumentId, x.Id });
            e.HasIndex(x => x.At);
        });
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
