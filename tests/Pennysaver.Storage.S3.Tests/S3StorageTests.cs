using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3.Tests;

public class S3StorageTests
{
    private static readonly DateTimeOffset Maintenant = new(2026, 07, 08, 12, 00, 00, TimeSpan.Zero);

    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();

    private static S3ConnectionSettings Reglages(int? retentionJours = null) => new(
        Endpoint: "http://localhost:9000",
        Region: "us-east-1",
        Bucket: "pennysaver-test",
        AccessKey: "cle-test",
        Secret: "secret-test",
        PathStyle: true,
        RetentionJours: retentionJours);

    private S3Storage Stockage(int? retentionJours = null)
        => new(_s3, Reglages(retentionJours), new HorlogeFigee(Maintenant));

    private static AmazonS3Exception IntrouvableS3() => new("introuvable")
    {
        StatusCode = HttpStatusCode.NotFound,
        ErrorCode = "NotFound",
    };

    /// <summary>Configure le mock PutObject et capture la requête + le contenu du flux (lu avant fermeture).</summary>
    private (Func<PutObjectRequest> Requete, Func<byte[]> Corps) CapturePutObject(string? versionId = "v42")
    {
        PutObjectRequest? requete = null;
        byte[]? corps = null;
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                requete = ci.Arg<PutObjectRequest>();
                using var ms = new MemoryStream();
                requete.InputStream.CopyTo(ms);
                corps = ms.ToArray();
                return new PutObjectResponse { VersionId = versionId };
            });
        return (() => requete ?? throw new InvalidOperationException("PutObjectAsync n'a pas été appelé."),
                () => corps ?? throw new InvalidOperationException("PutObjectAsync n'a pas été appelé."));
    }

    // ---------- PutAsync : Object Lock / rétention ----------

    [Fact]
    public async Task PutAsync_avec_retention_pose_ObjectLockMode_et_RetainUntilDate()
    {
        var (requete, _) = CapturePutObject();

        await Stockage(retentionJours: 30).PutAsync("dossier/fec.txt", new byte[] { 1, 2, 3 }, "text/plain");

        var r = requete();
        Assert.Equal(ObjectLockMode.Compliance, r.ObjectLockMode);
        Assert.Equal(Maintenant.UtcDateTime.AddDays(30), r.ObjectLockRetainUntilDate);
        // Les headers Object Lock exigent un digest : l'algorithme de checksum doit être positionné.
        Assert.Equal(ChecksumAlgorithm.SHA256, r.ChecksumAlgorithm);
    }

    [Fact]
    public async Task PutAsync_sans_retention_ne_pose_pas_ObjectLock()
    {
        var (requete, _) = CapturePutObject();

        await Stockage(retentionJours: null).PutAsync("dossier/fec.txt", new byte[] { 1, 2, 3 }, "text/plain");

        var r = requete();
        Assert.Null(r.ObjectLockMode);
        Assert.Null(r.ObjectLockRetainUntilDate);
    }

    // ---------- PutAsync : taille + VersionId ----------

    [Fact]
    public async Task PutAsync_remonte_la_taille_et_le_VersionId_de_la_reponse()
    {
        var (requete, corps) = CapturePutObject(versionId: "version-abc");
        var contenu = Encoding.UTF8.GetBytes("JournalCode|JournalLib|EcritureNum");

        var resultat = await Stockage().PutAsync("dossier/2023/fec.txt", contenu, "text/plain");

        Assert.Equal("dossier/2023/fec.txt", resultat.Key);
        Assert.Equal(contenu.Length, resultat.Octets);
        Assert.Equal("version-abc", resultat.VersionId);
        // Le contenu part bien tel quel, depuis la mémoire (jamais de fichier disque).
        Assert.Equal(contenu, corps());
        Assert.Equal("text/plain", requete().ContentType);
        Assert.Equal("pennysaver-test", requete().BucketName);
    }

    // ---------- EnsureBucketAsync ----------

    [Fact]
    public async Task EnsureBucketAsync_bucket_absent_cree_avec_ObjectLock_active()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());
        _s3.PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutBucketResponse());

        await Stockage().EnsureBucketAsync();

        await _s3.Received(1).PutBucketAsync(
            Arg.Is<PutBucketRequest>(r => r.BucketName == "pennysaver-test" && r.ObjectLockEnabledForBucket == true),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureBucketAsync_bucket_present_ne_cree_rien()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());

        await Stockage().EnsureBucketAsync();

        await _s3.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureBucketAsync_course_deja_cree_BucketAlreadyOwnedByYou_ne_leve_pas()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());
        _s3.PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("déjà à vous") { ErrorCode = "BucketAlreadyOwnedByYou" });

        // Ne doit pas lever : la course « déjà créé » est un succès.
        await Stockage().EnsureBucketAsync();
    }

    // ---------- ExistsAsync ----------

    [Fact]
    public async Task ExistsAsync_NotFound_renvoie_false()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());

        Assert.False(await Stockage().ExistsAsync("dossier/absent.pdf"));
    }

    [Fact]
    public async Task ExistsAsync_200_renvoie_true()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse());

        Assert.True(await Stockage().ExistsAsync("dossier/present.pdf"));
    }

    // ---------- GetAsync ----------

    [Fact]
    public async Task GetAsync_NotFound_renvoie_null()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());

        Assert.Null(await Stockage().GetAsync("dossier/absent.pdf"));
    }

    [Fact]
    public async Task GetAsync_renvoie_le_flux_de_la_reponse()
    {
        var flux = new MemoryStream(new byte[] { 0x25, 0x50, 0x44, 0x46 }); // %PDF
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectResponse { ResponseStream = flux });

        var resultat = await Stockage().GetAsync("dossier/piece.pdf");

        Assert.Same(flux, resultat);
    }

    // ---------- PutTombstoneAsync ----------

    [Fact]
    public async Task PutTombstoneAsync_pose_le_marqueur_sans_toucher_a_l_objet_d_origine()
    {
        var (requete, corps) = CapturePutObject();
        var info = new TombstoneInfo("ledger_entry", 987654, Maintenant, "supprimé côté PennyLane (changelog)");

        await Stockage().PutTombstoneAsync("aveia/demo_100195/justificatifs/F-123__na__na.pdf", info);

        var r = requete();
        Assert.Equal("aveia/demo_100195/justificatifs/F-123__na__na.pdf.tombstone.json", r.Key);
        Assert.Equal("application/json", r.ContentType);

        using var json = JsonDocument.Parse(corps());
        Assert.Equal("ledger_entry", json.RootElement.GetProperty("Ressource").GetString());
        Assert.Equal(987654, json.RootElement.GetProperty("RessourceId").GetInt64());
        Assert.Equal(Maintenant, json.RootElement.GetProperty("SupprimeLeUtc").GetDateTimeOffset());
        // JSON indenté (lisible par un humain qui inspecte le bucket).
        Assert.Contains("\n", Encoding.UTF8.GetString(corps()));

        // Un seul Put : le marqueur. Aucune suppression de l'objet d'origine.
        await _s3.Received(1).PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
        await _s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default(DeleteObjectRequest)!, default);
    }

    // ---------- CanConnectAsync ----------

    [Fact]
    public async Task CanConnectAsync_ok_renvoie_true_et_n_ecrit_rien()
    {
        _s3.ListBucketsAsync(Arg.Any<ListBucketsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListBucketsResponse());

        Assert.True(await Stockage().CanConnectAsync());

        await _s3.DidNotReceiveWithAnyArgs().PutObjectAsync(default(PutObjectRequest)!, default);
        await _s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, default);
    }

    [Fact]
    public async Task CanConnectAsync_credentials_invalides_renvoie_false()
    {
        _s3.ListBucketsAsync(Arg.Any<ListBucketsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("accès refusé") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "InvalidAccessKeyId" });

        Assert.False(await Stockage().CanConnectAsync());
    }

    /// <summary>Horloge figée pour vérifier exactement la date de rétention.</summary>
    private sealed class HorlogeFigee(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }
}
