using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pennysaver.Core.Entities;
using Pennysaver.Core.Security;
using Pennysaver.Core.Services;
using Pennysaver.Data;
using Pennysaver.PennyLane;
using Pennysaver.Storage.S3;
using Pennysaver.Worker;
using Xunit.Abstractions;

namespace Pennysaver.IntegrationTests;

/// <summary>
/// Test d'intégration RÉEL (brief 07 §5) : API PennyLane (compte de test, dossier 100195)
/// + MinIO local + PostgreSQL local (docker-compose up -d postgres minio).
/// Skippé proprement si PL_TOKEN absent ou si les services locaux ne répondent pas.
/// </summary>
public class SauvegardeReelleTests(ITestOutputHelper sortie)
{
    private const long DossierTestPlId = 100195; // « Dossier Test Kamal Choubrik »
    private const string PgConnexion = "Host=localhost;Port=5433;Database=pennysaver;Username=pennysaver;Password=pennysaver";
    private const string MinioEndpoint = "http://localhost:9010"; // 9010 : 9000 déjà pris par un autre projet local
    private const string MinioAccessKey = "minioadmin"; // credentials FACTICES de test (brief §5)
    private const string MinioSecret = "minioadmin";

    private static (ServiceProvider Services, string Bucket) ConstruireServices(string? bucketExistant = null)
    {
        // Reprend la clé maître du .env quand elle existe : les entités créées par le test restent
        // alors déchiffrables par l'app locale (démo/debug). Fallback : clé jetable aléatoire.
        var masterKey = EnvHelper.LireVariable("PENNYSAVER_MASTER_KEY")
                        ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var bucket = bucketExistant ?? $"pennysaver-it-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Db"] = PgConnexion,
            ["Database:Provider"] = "postgres",
            ["PENNYSAVER_MASTER_KEY"] = masterKey,
        }).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Information));
        services.AddPennysaverData(config);
        services.AddPennysaverPennyLane();
        services.AddPennysaverS3();
        services.AddPennysaverWorker();
        return (services.BuildServiceProvider(), bucket);
    }

    private static void VerifierPrerequisOuSkip(out string token)
    {
        var t = EnvHelper.LireVariable("PL_TOKEN");
        Skip.If(string.IsNullOrWhiteSpace(t), "PL_TOKEN absent (.env) — test réel skippé.");
        Skip.IfNot(EnvHelper.PortOuvert("localhost", 5433), "PostgreSQL absent sur localhost:5433 — lancer `docker compose up -d postgres minio`.");
        Skip.IfNot(EnvHelper.PortOuvert("localhost", 9010), "MinIO absent sur localhost:9010 — lancer `docker compose up -d postgres minio`.");
        token = t!;
    }

    [SkippableFact]
    public async Task Backfill_reel_puis_changelog_reel_dossier_100195()
    {
        VerifierPrerequisOuSkip(out var token);
        var (sp, bucket) = ConstruireServices();
        await using var _ = sp;

        using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(15));

        // --- Base : migrations ---
        await using (var scope0 = sp.CreateAsyncScope())
        {
            var db = scope0.ServiceProvider.GetRequiredService<PennysaverDbContext>();
            await db.Database.MigrateAsync(ct.Token);
        }

        // --- Seed : client → cabinet (token chiffré) → dossier 100195 + S3Config chiffrée ---
        Guid dossierId;
        await using (var scope1 = sp.CreateAsyncScope())
        {
            var db = scope1.ServiceProvider.GetRequiredService<PennysaverDbContext>();
            var protector = scope1.ServiceProvider.GetRequiredService<ISecretProtector>();

            var client = new Client { Nom = $"IT-{DateTime.UtcNow:HHmmss}" };
            var cabinet = new Cabinet { Client = client, Nom = "cabinet-test", TokenChiffre = protector.Protect(token) };
            var dossier = new Dossier { Cabinet = cabinet, PlCompanyId = DossierTestPlId, Nom = "Dossier Test Kamal Choubrik" };
            var s3 = new S3Config
            {
                Client = client,
                Endpoint = MinioEndpoint,
                Region = "us-east-1",
                Bucket = bucket,
                AccessKeyChiffre = protector.Protect(MinioAccessKey),
                SecretChiffre = protector.Protect(MinioSecret),
                PathStyle = true,
                RetentionJours = 1, // Object Lock COMPLIANCE 1 jour — prouve le WORM sans geler le volume de test
            };
            db.AddRange(client, cabinet, dossier, s3);
            await db.SaveChangesAsync(ct.Token);
            dossierId = dossier.Id;
        }

        // --- Backfill RÉEL : exercice 2023 seul (brief §5) ---
        Guid runBackfillId;
        await using (var scope2 = sp.CreateAsyncScope())
        {
            var backfill = scope2.ServiceProvider.GetRequiredService<IBackfillService>();
            runBackfillId = await backfill.RunAsync(dossierId, new BackfillOptions(ExerciceAnnee: 2023), ct.Token);
        }

        // --- Assertions côté base ---
        int nbPieces;
        await using (var scope3 = sp.CreateAsyncScope())
        {
            var db = scope3.ServiceProvider.GetRequiredService<PennysaverDbContext>();

            var run = await db.RunReports.SingleAsync(r => r.Id == runBackfillId, ct.Token);
            sortie.WriteLine($"RunReport backfill : statut={run.Statut} pièces={run.NbPieces} volume={run.VolumeOctets} o erreurs={(run.Erreurs is null ? "aucune" : run.Erreurs[..Math.Min(500, run.Erreurs.Length)])}");
            Assert.Equal(RunStatut.Ok, run.Statut);

            var pieces = await db.PiecesIndex.Where(p => p.DossierId == dossierId).ToListAsync(ct.Token);
            nbPieces = pieces.Count;
            sortie.WriteLine($"PieceIndex : {nbPieces} pièces indexées");
            Assert.True(nbPieces > 0, "aucune pièce indexée — le dossier 100195 en avait 13+ au POC");
            Assert.All(pieces, p =>
            {
                Assert.Equal(64, p.Sha256.Length);
                Assert.False(string.IsNullOrWhiteSpace(p.S3Key));
                Assert.False(string.IsNullOrWhiteSpace(p.PieceRef));
            });

            Assert.True(await db.Checkpoints.AnyAsync(c => c.DossierId == dossierId && c.Ressource.StartsWith("fec:"), ct.Token),
                "checkpoint FEC absent");
        }

        // --- Assertions côté MinIO : un vrai FEC + de vrais PDF ---
        using var s3Direct = new AmazonS3Client(MinioAccessKey, MinioSecret, new AmazonS3Config
        {
            ServiceURL = MinioEndpoint,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = Amazon.Runtime.ResponseChecksumValidation.WHEN_REQUIRED,
        });

        var objets = new List<S3Object>();
        string? continuation = null;
        do
        {
            var page = await s3Direct.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, ContinuationToken = continuation }, ct.Token);
            objets.AddRange(page.S3Objects ?? []);
            continuation = page.IsTruncated == true ? page.NextContinuationToken : null;
        } while (continuation is not null);

        sortie.WriteLine($"MinIO {bucket} : {objets.Count} objets");
        foreach (var o in objets.Take(30)) sortie.WriteLine($"  - {o.Key} ({o.Size} o)");

        var fec = objets.FirstOrDefault(o => o.Key.Contains("/fec_") && o.Key.EndsWith(".txt"));
        Assert.True(fec is not null, "aucun FEC dans MinIO");
        using (var rep = await s3Direct.GetObjectAsync(bucket, fec!.Key, ct.Token))
        using (var lecteur = new StreamReader(rep.ResponseStream))
        {
            var entete = new char[11];
            await lecteur.ReadBlockAsync(entete, 0, 11);
            Assert.Equal("JournalCode", new string(entete)); // 1re colonne réglementaire du FEC
        }
        sortie.WriteLine($"FEC vérifié : {fec.Key} ({fec.Size} o, commence par 'JournalCode')");

        var pdfs = objets.Where(o => o.Key.Contains("/justificatifs/") && o.Key.EndsWith(".pdf")).ToList();
        Assert.True(pdfs.Count > 0, "aucun PDF de justificatif dans MinIO");
        using (var rep = await s3Direct.GetObjectAsync(bucket, pdfs[0].Key, ct.Token))
        {
            var magic = new byte[5];
            await rep.ResponseStream.ReadExactlyAsync(magic, ct.Token);
            Assert.Equal("%PDF-"u8.ToArray(), magic);
        }
        sortie.WriteLine($"PDF vérifiés : {pdfs.Count} justificatifs (magic %PDF contrôlé sur le premier)");
        Assert.Equal(nbPieces, pdfs.Count);

        Assert.Contains(objets, o => o.Key.EndsWith("manifest/pieces_index.csv"));

        // --- GED (docs/03 §9) : fichiers DMS miroités sous ged/, index peuplé ---
        var ged = objets.Where(o => o.Key.Contains("/ged/")).ToList();
        sortie.WriteLine($"GED : {ged.Count} objets sous ged/ (le dossier test en portait 48 au 09/07/2026)");
        Assert.True(ged.Count >= 10, "trop peu de fichiers GED sauvegardés — le dossier 100195 en avait 48");
        await using (var scopeGed = sp.CreateAsyncScope())
        {
            var db = scopeGed.ServiceProvider.GetRequiredService<PennysaverDbContext>();
            var lignes = await db.GedIndexes.Where(g => g.DossierId == dossierId).ToListAsync(ct.Token);
            Assert.Equal(ged.Count, lignes.Count);
            Assert.All(lignes, l =>
            {
                Assert.Equal(64, l.Sha256.Length);
                Assert.False(string.IsNullOrWhiteSpace(l.Chemin));
            });
            sortie.WriteLine($"GedIndex : {lignes.Count} lignes, sha256 et chemins GED remplis");
        }
        Assert.Contains(objets, o => o.Key.EndsWith("manifest/ged_index.csv"));

        // --- Grand livre analytique : un xlsx par exercice ciblé ---
        var agl = objets.FirstOrDefault(o => o.Key.Contains("/2023/grand_livre_") && o.Key.EndsWith(".xlsx"));
        Assert.True(agl is not null, "grand livre analytique 2023 absent de MinIO");
        using (var rep = await s3Direct.GetObjectAsync(bucket, agl!.Key, ct.Token))
        {
            var magic = new byte[4];
            await rep.ResponseStream.ReadExactlyAsync(magic, ct.Token);
            Assert.Equal(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, magic); // xlsx = zip
        }
        sortie.WriteLine($"Grand livre vérifié : {agl.Key} ({agl.Size} o, magic PK zip/xlsx)");

        // --- WORM : l'objet FEC doit porter une rétention Object Lock COMPLIANCE ---
        var retention = await s3Direct.GetObjectRetentionAsync(new GetObjectRetentionRequest { BucketName = bucket, Key = fec.Key }, ct.Token);
        Assert.Equal(ObjectLockRetentionMode.Compliance, retention.Retention.Mode);
        sortie.WriteLine($"Object Lock vérifié : mode={retention.Retention.Mode} jusqu'au {retention.Retention.RetainUntilDate:u}");

        // --- Passe changelog v2 RÉELLE : le curseur doit avancer et être persisté ---
        await using (var scope4 = sp.CreateAsyncScope())
        {
            var changelog = scope4.ServiceProvider.GetRequiredService<IChangelogService>();
            var runDiffId = await changelog.RunAsync(dossierId, ct.Token);

            var db = scope4.ServiceProvider.GetRequiredService<PennysaverDbContext>();
            var runDiff = await db.RunReports.SingleAsync(r => r.Id == runDiffId, ct.Token);
            sortie.WriteLine($"RunReport diff : statut={runDiff.Statut} erreurs={(runDiff.Erreurs is null ? "aucune" : runDiff.Erreurs[..Math.Min(300, runDiff.Erreurs.Length)])}");
            Assert.Equal(RunStatut.Ok, runDiff.Statut);

            var cp = await db.Checkpoints.SingleOrDefaultAsync(
                c => c.DossierId == dossierId && c.Ressource == "changelog:ledger_entry_lines", ct.Token);
            Assert.True(cp is not null, "checkpoint changelog:ledger_entry_lines absent");
            Assert.True(cp!.DernierCursor is not null || cp.DernierProcessedAtUtc is not null,
                "le checkpoint changelog ne porte ni curseur ni processed_at");
            sortie.WriteLine($"Checkpoint changelog persisté : cursor={(cp.DernierCursor is null ? "∅" : "présent")} processed_at={cp.DernierProcessedAtUtc:u}");

            var premierUpdate = cp.UpdatedAtUtc;

            // 2e passe : reprise sur curseur sans erreur, checkpoint retouché
            var changelog2 = scope4.ServiceProvider.GetRequiredService<IChangelogService>();
            await changelog2.RunAsync(dossierId, ct.Token);
            await db.Entry(cp).ReloadAsync(ct.Token);
            Assert.True(cp.UpdatedAtUtc >= premierUpdate, "le checkpoint n'a pas été retouché par la 2e passe");
            sortie.WriteLine("2e passe changelog OK (reprise sur curseur, checkpoint mis à jour)");
        }
    }
}
