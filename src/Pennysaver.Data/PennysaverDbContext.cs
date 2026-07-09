using Microsoft.EntityFrameworkCore;
using Pennysaver.Core.Entities;

namespace Pennysaver.Data;

public class PennysaverDbContext(DbContextOptions<PennysaverDbContext> options) : DbContext(options)
{
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Cabinet> Cabinets => Set<Cabinet>();
    public DbSet<Dossier> Dossiers => Set<Dossier>();
    public DbSet<S3Config> S3Configs => Set<S3Config>();
    public DbSet<PieceIndex> PiecesIndex => Set<PieceIndex>();
    public DbSet<GedIndex> GedIndexes => Set<GedIndex>();
    public DbSet<Checkpoint> Checkpoints => Set<Checkpoint>();
    public DbSet<RunReport> RunReports => Set<RunReport>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Client>(e =>
        {
            e.Property(x => x.Nom).HasMaxLength(200).IsRequired();
        });

        b.Entity<Cabinet>(e =>
        {
            e.Property(x => x.Nom).HasMaxLength(200).IsRequired();
            e.HasOne(x => x.Client).WithMany(x => x.Cabinets)
                .HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Dossier>(e =>
        {
            e.Property(x => x.Nom).HasMaxLength(300).IsRequired();
            e.HasOne(x => x.Cabinet).WithMany(x => x.Dossiers)
                .HasForeignKey(x => x.CabinetId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CabinetId, x.PlCompanyId }).IsUnique();
        });

        b.Entity<S3Config>(e =>
        {
            e.HasOne(x => x.Client).WithOne(x => x.S3Config)
                .HasForeignKey<S3Config>(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.ClientId).IsUnique();
        });

        b.Entity<PieceIndex>(e =>
        {
            e.HasOne(x => x.Dossier).WithMany()
                .HasForeignKey(x => x.DossierId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DossierId, x.PlLedgerEntryId }).IsUnique();
            e.Property(x => x.Montant).HasPrecision(18, 2);
            e.Property(x => x.PieceRef).HasMaxLength(100);
            e.Property(x => x.Sha256).HasMaxLength(64);
        });

        b.Entity<GedIndex>(e =>
        {
            e.HasOne(x => x.Dossier).WithMany()
                .HasForeignKey(x => x.DossierId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DossierId, x.PlFileId }).IsUnique();
            e.Property(x => x.Nom).HasMaxLength(300);
            e.Property(x => x.Sha256).HasMaxLength(64);
        });

        b.Entity<Checkpoint>(e =>
        {
            e.HasKey(x => new { x.DossierId, x.Ressource });
            e.Property(x => x.Ressource).HasMaxLength(100);
            e.HasOne(x => x.Dossier).WithMany()
                .HasForeignKey(x => x.DossierId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RunReport>(e =>
        {
            e.HasOne(x => x.Dossier).WithMany()
                .HasForeignKey(x => x.DossierId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Statut).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.DossierId, x.DebutUtc });
        });
    }
}
