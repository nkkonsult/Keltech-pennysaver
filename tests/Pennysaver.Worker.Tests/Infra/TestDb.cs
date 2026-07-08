using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Pennysaver.Data;

namespace Pennysaver.Worker.Tests.Infra;

/// <summary>Base SQLite in-memory partagée : une connexion maintenue ouverte, plusieurs DbContexts
/// (un par « scope » simulé) voient les mêmes données. Aucune E/S disque, aucun réseau.</summary>
public sealed class TestDb : IDisposable
{
    private readonly SqliteConnection _connexion;

    public DbContextOptions<PennysaverDbContext> Options { get; }

    public TestDb()
    {
        _connexion = new SqliteConnection("DataSource=:memory:");
        _connexion.Open();
        Options = new DbContextOptionsBuilder<PennysaverDbContext>()
            .UseSqlite(_connexion)
            .Options;
        using var db = new PennysaverDbContext(Options);
        db.Database.EnsureCreated();
    }

    public PennysaverDbContext CreerContexte() => new(Options);

    public void Dispose() => _connexion.Dispose();
}
