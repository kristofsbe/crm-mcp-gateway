using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Data;

public sealed class GatewayDb(DbContextOptions<GatewayDb> options) : DbContext(options)
{
    public DbSet<PendingAction> PendingActions => Set<PendingAction>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PendingAction>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).ValueGeneratedNever();
            e.Property(a => a.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.UserId).HasMaxLength(200);
            e.Property(a => a.CaseId).HasMaxLength(200);
            e.Property(a => a.Text).HasMaxLength(Policy.MaxNoteLength);
            e.Property<byte[]>("Version").IsRowVersion(); // two approvals at once: only one wins
            e.HasIndex(a => new { a.UserId, a.CreatedAt });
        });

        b.Entity<AuditEntry>(e =>
        {
            e.Property(a => a.UserId).HasMaxLength(200);
            e.Property(a => a.Tool).HasMaxLength(50);
            e.Property(a => a.Decision).HasMaxLength(300);
            e.HasIndex(a => a.At);
        });
    }

    /// <summary>The audit log is append-only from the application's point of view (BR8).</summary>
    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        if (ChangeTracker.Entries<AuditEntry>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit entries cannot be changed or deleted.");
        return base.SaveChangesAsync(ct);
    }

    public override int SaveChanges() => throw new NotSupportedException("Use SaveChangesAsync.");
}

/// <summary>One tool call or approval decision. Arguments are masked; results are recorded as field names only.</summary>
public sealed class AuditEntry
{
    public long Id { get; init; }
    public DateTimeOffset At { get; init; }
    public required string UserId { get; init; }
    public required string Tool { get; init; }
    public required string Arguments { get; init; }
    public required string ResultFields { get; init; }
    public required string Decision { get; init; }
    public string? Crm { get; init; }
    public int LatencyMs { get; init; }
    public required string CorrelationId { get; init; }

    public bool IsDenied => Decision.StartsWith("denied", StringComparison.Ordinal);
}
