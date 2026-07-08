using Microsoft.EntityFrameworkCore;
using Pennysaver.Core.Entities;

namespace Pennysaver.Data.Tests;

/// <summary>Cloisonnement : une requête filtrée sur ClientId=A ne renvoie JAMAIS d'entités du
/// client B, navigations en cascade comprises (cabinets → dossiers → pièces/checkpoints/runs).</summary>
public class CloisonnementClientsTests : IDisposable
{
    private readonly SqliteInMemoryDb _db = new();
    private readonly Guid _clientA;
    private readonly Guid _clientB;

    public CloisonnementClientsTests()
    {
        using var ctx = _db.CreateContext();
        _clientA = Seed(ctx, "A");
        _clientB = Seed(ctx, "B");
        ctx.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Crée pour un client : 2 cabinets × 2 dossiers, chacun avec pièce, checkpoint et run.</summary>
    private static Guid Seed(PennysaverDbContext ctx, string suffixe)
    {
        var client = new Client { Nom = $"Client {suffixe}" };
        ctx.Clients.Add(client);
        long plCompanyId = suffixe == "A" ? 100_000 : 200_000;

        for (int c = 1; c <= 2; c++)
        {
            var cabinet = new Cabinet { ClientId = client.Id, Nom = $"Cabinet {suffixe}{c}", TokenChiffre = [1, 2, 3] };
            ctx.Cabinets.Add(cabinet);
            for (int d = 1; d <= 2; d++)
            {
                var dossier = new Dossier
                {
                    CabinetId = cabinet.Id,
                    PlCompanyId = ++plCompanyId,
                    Nom = $"Dossier {suffixe}{c}-{d}",
                };
                ctx.Dossiers.Add(dossier);
                ctx.PiecesIndex.Add(new PieceIndex
                {
                    DossierId = dossier.Id,
                    PlLedgerEntryId = plCompanyId * 10 + d,
                    PieceRef = $"P-{suffixe}{c}{d}",
                    S3Key = $"cle/{suffixe}",
                    Sha256 = new string('0', 64),
                    Filename = "piece.pdf",
                });
                ctx.Checkpoints.Add(new Checkpoint
                {
                    DossierId = dossier.Id,
                    Ressource = CheckpointRessources.LedgerEntries,
                    DernierCursor = "3",
                });
                ctx.RunReports.Add(new RunReport { DossierId = dossier.Id, Type = RunType.Backfill });
            }
        }

        return client.Id;
    }

    [Fact]
    public void Cabinets_et_dossiers_filtres_sur_A_ne_contiennent_rien_de_B()
    {
        using var ctx = _db.CreateContext();

        var cabinets = ctx.Cabinets
            .Include(c => c.Dossiers)
            .Where(c => c.ClientId == _clientA)
            .ToList();

        Assert.Equal(2, cabinets.Count);
        Assert.All(cabinets, c => Assert.Equal(_clientA, c.ClientId));
        var dossiers = cabinets.SelectMany(c => c.Dossiers).ToList();
        Assert.Equal(4, dossiers.Count);
        Assert.All(dossiers, d => Assert.StartsWith("Dossier A", d.Nom));
        Assert.All(dossiers, d => Assert.InRange(d.PlCompanyId, 100_001, 199_999));
    }

    [Fact]
    public void Pieces_checkpoints_et_runs_filtres_sur_A_ne_contiennent_rien_de_B()
    {
        using var ctx = _db.CreateContext();

        var dossiersB = ctx.Dossiers
            .Where(d => d.Cabinet!.ClientId == _clientB)
            .Select(d => d.Id)
            .ToHashSet();
        Assert.Equal(4, dossiersB.Count);

        var pieces = ctx.PiecesIndex
            .Where(p => p.Dossier!.Cabinet!.ClientId == _clientA)
            .ToList();
        Assert.Equal(4, pieces.Count);
        Assert.All(pieces, p => Assert.DoesNotContain(p.DossierId, dossiersB));
        Assert.All(pieces, p => Assert.StartsWith("P-A", p.PieceRef));

        var checkpoints = ctx.Checkpoints
            .Where(cp => cp.Dossier!.Cabinet!.ClientId == _clientA)
            .ToList();
        Assert.Equal(4, checkpoints.Count);
        Assert.All(checkpoints, cp => Assert.DoesNotContain(cp.DossierId, dossiersB));

        var runs = ctx.RunReports
            .Where(r => r.Dossier!.Cabinet!.ClientId == _clientA)
            .ToList();
        Assert.Equal(4, runs.Count);
        Assert.All(runs, r => Assert.DoesNotContain(r.DossierId, dossiersB));
    }

    [Fact]
    public void Chargement_navigation_complete_du_client_A_ne_remonte_que_A()
    {
        using var ctx = _db.CreateContext();

        var client = ctx.Clients
            .Include(c => c.Cabinets).ThenInclude(c => c.Dossiers)
            .Include(c => c.S3Config)
            .Single(c => c.Id == _clientA);

        Assert.Equal("Client A", client.Nom);
        Assert.Equal(2, client.Cabinets.Count);
        Assert.All(client.Cabinets.SelectMany(c => c.Dossiers),
            d => Assert.StartsWith("Dossier A", d.Nom));
    }
}
