using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pennysaver.Core.Entities;
using Pennysaver.Core.PennyLane;
using Pennysaver.Core.Storage;
using Pennysaver.Data;

namespace Pennysaver.Worker.Tests.Infra;

/// <summary>Harnais commun : base SQLite in-memory, FakeTimeProvider, mocks NSubstitute
/// (clients PennyLane, stockage) et capture en mémoire des objets « uploadés ».</summary>
public sealed class Harnais : IDisposable
{
    public static readonly DateTimeOffset Depart = new(2026, 7, 8, 10, 0, 0, TimeSpan.Zero);

    public TestDb Db { get; } = new();
    public FakeTimeProvider Temps { get; } = new(Depart);
    public FakeSecretProtector Protecteur { get; } = new();
    public IFirmV1Client Firm { get; } = Substitute.For<IFirmV1Client>();
    public ICompanyV2Client V2 { get; } = Substitute.For<ICompanyV2Client>();
    public IPennyLaneClientFactory Clients { get; } = Substitute.For<IPennyLaneClientFactory>();
    public IStorage Storage { get; } = Substitute.For<IStorage>();
    public IStorageFactory Storages { get; } = Substitute.For<IStorageFactory>();

    /// <summary>Objets écrits dans le stockage mocké : (clé, contenu, content-type).</summary>
    public List<(string Cle, byte[] Contenu, string ContentType)> Objets { get; } = [];

    public Harnais()
    {
        Clients.CreateFirmV1(Arg.Any<string>()).Returns(Firm);
        Clients.CreateV2(Arg.Any<string>()).Returns(V2);
        Storages.Create(Arg.Any<S3ConnectionSettings>()).Returns(Storage);

        Storage.PutAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var cle = ci.ArgAt<string>(0);
                var contenu = ci.ArgAt<ReadOnlyMemory<byte>>(1).ToArray();
                Objets.Add((cle, contenu, ci.ArgAt<string>(2)));
                return Task.FromResult(new StoragePutResult(cle, contenu.Length, null));
            });

        // Défauts sûrs : snapshots vides, aucun exercice, pages vides.
        Firm.GetRawAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(JsonDocument.Parse("""{"items":[]}""")));
        Firm.GetFiscalYearsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new List<PlFiscalYear>());
        Firm.GetLedgerEntriesPageAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PlPage<PlLedgerEntry>([], 0, 1, 1));
        Firm.GetDmsFilesPageAsync(Arg.Any<long>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PlCursorPage<PlDmsFile>([], false, null));
        V2.GetChangelogPageAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<DateTimeOffset?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlChangelogPage([], false, null));
    }

    public BackfillService CreerBackfill(PennysaverDbContext db, WorkerOptions? options = null) =>
        new(db, Protecteur, Clients, Storages, Temps,
            Microsoft.Extensions.Options.Options.Create(options ?? new WorkerOptions()),
            NullLogger<BackfillService>.Instance);

    public ChangelogService CreerChangelog(PennysaverDbContext db) =>
        new(db, Protecteur, Clients, Temps, NullLogger<ChangelogService>.Instance);

    /// <summary>MonitoringQueries crée/dispose son PROPRE contexte par méthode (IDbContextFactory) :
    /// la fabrique de test ouvre des contextes sur la base SQLite in-memory partagée.</summary>
    public MonitoringQueries CreerMonitoring() =>
        new(new FabriqueContexteTest(Db), Temps);

    private sealed class FabriqueContexteTest(TestDb db) : IDbContextFactory<PennysaverDbContext>
    {
        public PennysaverDbContext CreateDbContext() => db.CreerContexte();
    }

    /// <summary>Sème client + cabinet + dossier (PlCompanyId 100195) et, en option, la config S3.</summary>
    public (Client Client, Cabinet Cabinet, Dossier Dossier) Semer(PennysaverDbContext db, bool avecS3 = true)
    {
        var client = new Client { Nom = "AVEIA" };
        var cabinet = new Cabinet { Client = client, Nom = "Cabinet Gentile", TokenChiffre = Protecteur.Protect("token-secret") };
        var dossier = new Dossier { Cabinet = cabinet, PlCompanyId = 100195, Nom = "Dossier Démo", Actif = true };
        db.AddRange(client, cabinet, dossier);
        if (avecS3)
        {
            db.Add(new S3Config
            {
                Client = client,
                Endpoint = "http://minio.local:9000",
                Region = "us-east-1",
                Bucket = "aveia-sauvegarde",
                AccessKeyChiffre = Protecteur.Protect("access-key"),
                SecretChiffre = Protecteur.Protect("secret-key"),
                PathStyle = true,
            });
        }
        db.SaveChanges();
        return (client, cabinet, dossier);
    }

    /// <summary>Fait avancer le temps factice par pas jusqu'à la fin de la tâche
    /// (nécessaire pour les Task.Delay pilotés par TimeProvider, ex. poll FEC).</summary>
    public async Task<T> ExecuterAvecTempsAsync<T>(Task<T> tache, TimeSpan? pas = null)
    {
        var chrono = Stopwatch.StartNew();
        var pasEffectif = pas ?? TimeSpan.FromSeconds(1);
        while (!tache.IsCompleted)
        {
            if (chrono.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("La tâche testée ne se termine pas (temps réel : 20 s).");
            Temps.Advance(pasEffectif);
            await Task.Delay(5);
        }
        return await tache;
    }

    public void Dispose() => Db.Dispose();
}
