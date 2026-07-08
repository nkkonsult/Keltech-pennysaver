using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Pennysaver.Data;

namespace Pennysaver.Data.Tests;

/// <summary>Base SQLite in-memory pour les tests EF : la connexion "DataSource=:memory:" est
/// maintenue ouverte pendant toute la vie de l'instance (sinon la base disparaît).</summary>
public sealed class SqliteInMemoryDb : IDisposable
{
    public SqliteConnection Connection { get; }
    public DbContextOptions<PennysaverDbContext> Options { get; }

    public SqliteInMemoryDb()
    {
        Connection = new SqliteConnection("DataSource=:memory:");
        Connection.Open();
        Options = new DbContextOptionsBuilder<PennysaverDbContext>()
            .UseSqlite(Connection)
            .Options;

        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    public PennysaverDbContext CreateContext() => new(Options);

    public void Dispose() => Connection.Dispose();
}
