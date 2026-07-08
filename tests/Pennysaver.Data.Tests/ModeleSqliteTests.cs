using Pennysaver.Core.Entities;

namespace Pennysaver.Data.Tests;

/// <summary>Preuve provider-agnostique : le modèle EF complet fonctionne sur SQLite
/// (EnsureCreated + insertion/relecture de chaque entité, PK composite Checkpoint comprise).</summary>
public class ModeleSqliteTests : IDisposable
{
    private readonly SqliteInMemoryDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Chaque_entite_s_insere_et_se_relit_sur_sqlite()
    {
        var client = new Client { Nom = "Client Test" };
        var cabinet = new Cabinet { ClientId = client.Id, Nom = "Cabinet Test", TokenChiffre = [0x01, 0x02] };
        var dossier = new Dossier
        {
            CabinetId = cabinet.Id,
            PlCompanyId = 100195,
            Nom = "Dossier démo",
            DernierBackfillUtc = DateTimeOffset.UtcNow,
            BackfillTermine = true,
            ResyncPiecesRequis = true,
        };
        var s3 = new S3Config
        {
            ClientId = client.Id,
            Endpoint = "http://localhost:9000",
            Region = "us-east-1",
            Bucket = "pennysaver",
            AccessKeyChiffre = [0x0A],
            SecretChiffre = [0x0B],
            PathStyle = true,
            RetentionJours = 3650,
        };
        var piece = new PieceIndex
        {
            DossierId = dossier.Id,
            PlLedgerEntryId = 42,
            PieceRef = "F-2023-001",
            InvoiceNumber = "INV-1",
            EcritureNum = "E-1",
            Date = new DateOnly(2023, 6, 15),
            Journal = "VE",
            Tiers = "ACME Sàrl",
            Montant = 1234.56m,
            S3Key = "cab/dossier/justificatifs/F-2023-001.pdf",
            Sha256 = new string('a', 64),
            Filename = "facture.pdf",
        };
        var checkpoint = new Checkpoint
        {
            DossierId = dossier.Id,
            Ressource = CheckpointRessources.Fec(789),
            DernierProcessedAtUtc = DateTimeOffset.UtcNow.AddDays(-1),
            DernierCursor = "curseur-opaque",
        };
        var run = new RunReport
        {
            DossierId = dossier.Id,
            Type = RunType.Diff,
            FinUtc = DateTimeOffset.UtcNow,
            Statut = RunStatut.Ok,
            NbPieces = 12,
            VolumeOctets = 987_654,
            Erreurs = null,
        };

        using (var ctx = _db.CreateContext())
        {
            ctx.AddRange(client, cabinet, dossier, s3, piece, checkpoint, run);
            ctx.SaveChanges();
        }

        using (var ctx = _db.CreateContext())
        {
            Assert.Equal("Client Test", ctx.Clients.Single(c => c.Id == client.Id).Nom);
            Assert.Equal([0x01, 0x02], ctx.Cabinets.Single(c => c.Id == cabinet.Id).TokenChiffre);

            var dossierLu = ctx.Dossiers.Single(d => d.Id == dossier.Id);
            Assert.Equal(100195, dossierLu.PlCompanyId);
            Assert.True(dossierLu.BackfillTermine);
            Assert.True(dossierLu.ResyncPiecesRequis);
            Assert.NotNull(dossierLu.DernierBackfillUtc);

            var s3Lu = ctx.S3Configs.Single(s => s.Id == s3.Id);
            Assert.Equal("pennysaver", s3Lu.Bucket);
            Assert.Equal(3650, s3Lu.RetentionJours);

            var pieceLue = ctx.PiecesIndex.Single(p => p.Id == piece.Id);
            Assert.Equal(new DateOnly(2023, 6, 15), pieceLue.Date);
            Assert.Equal(1234.56m, pieceLue.Montant);
            Assert.Equal("F-2023-001", pieceLue.PieceRef);

            // PK composite (DossierId, Ressource)
            var checkpointLu = ctx.Checkpoints.Find(dossier.Id, CheckpointRessources.Fec(789));
            Assert.NotNull(checkpointLu);
            Assert.Equal("curseur-opaque", checkpointLu.DernierCursor);

            var runLu = ctx.RunReports.Single(r => r.Id == run.Id);
            Assert.Equal(RunType.Diff, runLu.Type);
            Assert.Equal(RunStatut.Ok, runLu.Statut);
            Assert.Equal(987_654, runLu.VolumeOctets);
        }
    }

    [Fact]
    public void Dedup_PieceIndex_unique_sur_DossierId_PlLedgerEntryId()
    {
        using var ctx = _db.CreateContext();
        var client = new Client { Nom = "C" };
        var cabinet = new Cabinet { ClientId = client.Id, Nom = "K", TokenChiffre = [1] };
        var dossier = new Dossier { CabinetId = cabinet.Id, PlCompanyId = 1, Nom = "D" };
        ctx.AddRange(client, cabinet, dossier);
        ctx.PiecesIndex.Add(new PieceIndex { DossierId = dossier.Id, PlLedgerEntryId = 7, PieceRef = "x", S3Key = "k", Sha256 = "s", Filename = "f" });
        ctx.SaveChanges();

        ctx.PiecesIndex.Add(new PieceIndex { DossierId = dossier.Id, PlLedgerEntryId = 7, PieceRef = "y", S3Key = "k2", Sha256 = "s2", Filename = "f2" });
        Assert.ThrowsAny<Exception>(() => ctx.SaveChanges()); // contrainte unique violée
    }

    [Fact]
    public void Suppression_d_un_client_cascade_sur_toute_la_hierarchie()
    {
        Guid clientId;
        using (var ctx = _db.CreateContext())
        {
            var client = new Client { Nom = "À supprimer" };
            var cabinet = new Cabinet { ClientId = client.Id, Nom = "K", TokenChiffre = [1] };
            var dossier = new Dossier { CabinetId = cabinet.Id, PlCompanyId = 9, Nom = "D" };
            ctx.AddRange(client, cabinet, dossier,
                new S3Config { ClientId = client.Id, Endpoint = "e", Region = "r", Bucket = "b", AccessKeyChiffre = [1], SecretChiffre = [1] },
                new PieceIndex { DossierId = dossier.Id, PlLedgerEntryId = 1, PieceRef = "p", S3Key = "k", Sha256 = "s", Filename = "f" },
                new Checkpoint { DossierId = dossier.Id, Ressource = CheckpointRessources.LedgerEntries },
                new RunReport { DossierId = dossier.Id });
            ctx.SaveChanges();
            clientId = client.Id;
        }

        using (var ctx = _db.CreateContext())
        {
            ctx.Clients.Remove(ctx.Clients.Single(c => c.Id == clientId));
            ctx.SaveChanges();
        }

        using (var ctx = _db.CreateContext())
        {
            Assert.Empty(ctx.Cabinets);
            Assert.Empty(ctx.Dossiers);
            Assert.Empty(ctx.S3Configs);
            Assert.Empty(ctx.PiecesIndex);
            Assert.Empty(ctx.Checkpoints);
            Assert.Empty(ctx.RunReports);
        }
    }
}
