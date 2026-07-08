using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Pennysaver.Data;

/// <summary>Factory design-time pour `dotnet ef migrations` : cible Npgsql (provider de déploiement)
/// avec une chaîne de connexion factice — la génération de migration ne se connecte pas à la base.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PennysaverDbContext>
{
    public PennysaverDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PennysaverDbContext>()
            .UseNpgsql("Host=localhost;Port=5433;Database=pennysaver_design;Username=design;Password=design")
            .Options;
        return new PennysaverDbContext(options);
    }
}
