using Microsoft.EntityFrameworkCore;

namespace Cadence.Worker.Persistence;

public sealed class WorkerDbContext(DbContextOptions<WorkerDbContext> options) : DbContext(options)
{
    public DbSet<WorkerJob> Jobs => Set<WorkerJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkerJob>(entity =>
        {
            entity.ToTable("worker_jobs");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.EventId).IsUnique();
            entity.HasIndex(x => new { x.Status, x.LeaseExpiresAt });
            entity.Property(x => x.Action).HasMaxLength(40).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(20).IsRequired();
            entity.Property(x => x.LastError).HasMaxLength(2000);
        });
    }
}
