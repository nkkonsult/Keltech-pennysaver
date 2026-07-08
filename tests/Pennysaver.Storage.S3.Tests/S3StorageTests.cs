using System.Net;
using System.Security.Cryptography;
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

    private static AmazonS3Exception AccesRefuseS3() => new("accès refusé")
    {
        StatusCode = HttpStatusCode.Forbidden,
        ErrorCode = "AccessDenied",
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

    /// <summary>Bucket présent, Object Lock activé — le cas nominal d'un bucket créé par PennySaver.</summary>
    private void BucketPresentAvecObjectLock()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());
        _s3.GetObjectLockConfigurationAsync(Arg.Any<GetObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectLockConfigurationResponse
            {
                ObjectLockConfiguration = new ObjectLockConfiguration { ObjectLockEnabled = ObjectLockEnabled.Enabled },
            });
    }

    // ---------- PutAsync : Object Lock / rétention / checksum ----------

    [Fact]
    public async Task PutAsync_avec_retention_pose_ObjectLockMode_RetainUntilDate_et_ChecksumSHA256()
    {
        var (requete, _) = CapturePutObject();
        var contenu = new byte[] { 1, 2, 3 };

        await Stockage(retentionJours: 30).PutAsync("dossier/fec.txt", contenu, "text/plain");

        var r = requete();
        Assert.Equal(ObjectLockMode.Compliance, r.ObjectLockMode);
        Assert.Equal(Maintenant.UtcDateTime.AddDays(30), r.ObjectLockRetainUntilDate);
        // Les headers Object Lock exigent un digest : la VALEUR du checksum doit partir avec la requête.
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(contenu)), r.ChecksumSHA256);
        // ChecksumAlgorithm ne doit PAS être posé : avec RequestChecksumCalculation=WHEN_REQUIRED,
        // le SDK enverrait x-amz-sdk-checksum-algorithm SANS checksum → 400 sur AWS S3 réel.
        Assert.Null(r.ChecksumAlgorithm);
    }

    [Fact]
    public async Task PutAsync_sans_retention_ne_pose_pas_ObjectLock_mais_pose_toujours_le_checksum()
    {
        var (requete, _) = CapturePutObject();
        var contenu = new byte[] { 1, 2, 3 };

        await Stockage(retentionJours: null).PutAsync("dossier/fec.txt", contenu, "text/plain");

        var r = requete();
        Assert.Null(r.ObjectLockMode);
        Assert.Null(r.ObjectLockRetainUntilDate);
        // Intégrité de bout en bout : le checksum SHA-256 est posé rétention ou pas.
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(contenu)), r.ChecksumSHA256);
        Assert.Null(r.ChecksumAlgorithm);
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

    [Fact]
    public async Task PutAsync_slice_de_buffer_envoie_exactement_la_fenetre_du_slice()
    {
        // Le tableau sous-jacent est réutilisé sans copie (MemoryMarshal.TryGetArray) :
        // seule la fenêtre [offset, offset+count) du slice doit partir, pas le buffer entier.
        var (_, corps) = CapturePutObject();
        var buffer = Encoding.UTF8.GetBytes("###contenu-utile###");
        var slice = buffer.AsMemory(3, buffer.Length - 6);

        var resultat = await Stockage().PutAsync("dossier/x.bin", slice, "application/octet-stream");

        Assert.Equal(Encoding.UTF8.GetBytes("contenu-utile"), corps());
        Assert.Equal(slice.Length, resultat.Octets);
    }

    // ---------- EnsureBucketAsync : création ----------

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
    public async Task EnsureBucketAsync_creation_avec_retention_pose_la_retention_par_defaut_du_bucket()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());
        _s3.PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutBucketResponse());
        _s3.PutObjectLockConfigurationAsync(Arg.Any<PutObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutObjectLockConfigurationResponse());

        await Stockage(retentionJours: 30).EnsureBucketAsync();

        // Défense en profondeur : rétention COMPLIANCE par défaut au niveau du bucket,
        // pour tout put futur qui omettrait les en-têtes Object Lock.
        await _s3.Received(1).PutObjectLockConfigurationAsync(
            Arg.Is<PutObjectLockConfigurationRequest>(r =>
                r.BucketName == "pennysaver-test"
                && r.ObjectLockConfiguration.ObjectLockEnabled == ObjectLockEnabled.Enabled
                && r.ObjectLockConfiguration.Rule.DefaultRetention.Mode == ObjectLockRetentionMode.Compliance
                && r.ObjectLockConfiguration.Rule.DefaultRetention.Days == 30),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureBucketAsync_creation_sans_retention_ne_pose_pas_de_retention_par_defaut()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());
        _s3.PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutBucketResponse());

        await Stockage(retentionJours: null).EnsureBucketAsync();

        await _s3.DidNotReceiveWithAnyArgs()
            .PutObjectLockConfigurationAsync(default(PutObjectLockConfigurationRequest)!, default);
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

    // ---------- EnsureBucketAsync : bucket pré-existant (vérification Object Lock) ----------

    [Fact]
    public async Task EnsureBucketAsync_bucket_present_avec_ObjectLock_ne_cree_rien()
    {
        BucketPresentAvecObjectLock();

        await Stockage().EnsureBucketAsync();

        await _s3.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureBucketAsync_bucket_present_sans_ObjectLock_leve_une_erreur_actionnable()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());
        // Réponse sans configuration Object Lock : le bucket a été créé hors PennySaver, sans WORM.
        _s3.GetObjectLockConfigurationAsync(Arg.Any<GetObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectLockConfigurationResponse());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Stockage().EnsureBucketAsync());

        // Message français actionnable : nommer le bucket et dire quoi faire.
        Assert.Contains("Object Lock", ex.Message);
        Assert.Contains("pennysaver-test", ex.Message);
        Assert.Contains("Supprimez-le", ex.Message);
    }

    [Theory]
    [InlineData("ObjectLockConfigurationNotFoundError", HttpStatusCode.NotFound)] // AWS S3
    [InlineData("InvalidRequest", HttpStatusCode.BadRequest)] // certaines implémentations compatibles
    public async Task EnsureBucketAsync_erreur_pas_de_configuration_ObjectLock_leve_une_erreur_actionnable(
        string errorCode, HttpStatusCode statusCode)
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());
        _s3.GetObjectLockConfigurationAsync(Arg.Any<GetObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("pas de configuration Object Lock")
            {
                ErrorCode = errorCode,
                StatusCode = statusCode,
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Stockage().EnsureBucketAsync());

        Assert.Contains("Object Lock", ex.Message);
    }

    [Fact]
    public async Task EnsureBucketAsync_verification_ObjectLock_indeterminee_403_est_toleree()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());
        // 403 (credentials scopés sans s3:GetBucketObjectLockConfiguration) : indéterminé → on ne bloque pas.
        _s3.GetObjectLockConfigurationAsync(Arg.Any<GetObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(AccesRefuseS3());

        await Stockage().EnsureBucketAsync(); // ne doit pas lever

        await _s3.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureBucketAsync_HeadBucket_403_considere_le_bucket_existant_sans_PutBucket()
    {
        // Policy sans s3:ListBucket : HeadBucket répond 403 alors que le bucket existe (sémantique S3).
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(AccesRefuseS3());
        // La vérification Object Lock répondra 403 aussi → chemin « indéterminé → tolérer ».
        _s3.GetObjectLockConfigurationAsync(Arg.Any<GetObjectLockConfigurationRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(AccesRefuseS3());

        await Stockage().EnsureBucketAsync(); // ne doit pas lever : les puts, eux, peuvent marcher

        await _s3.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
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
    public async Task CanConnectAsync_HeadBucket_ok_renvoie_true_et_n_ecrit_rien()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());

        Assert.True(await Stockage().CanConnectAsync());

        await _s3.DidNotReceiveWithAnyArgs().PutObjectAsync(default(PutObjectRequest)!, default);
        await _s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, default);
        // Pas de ListBuckets : faux négatif garanti avec des credentials scopés au bucket.
        await _s3.DidNotReceiveWithAnyArgs().ListBucketsAsync(default(ListBucketsRequest)!, default);
    }

    [Fact]
    public async Task CanConnectAsync_bucket_absent_renvoie_true_car_la_connectivite_est_prouvee()
    {
        // NotFound = le service a répondu : credentials + endpoint OK, le bucket sera créé par EnsureBucket.
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(IntrouvableS3());

        Assert.True(await Stockage().CanConnectAsync());
    }

    [Fact]
    public async Task CanConnectAsync_credentials_invalides_renvoie_false()
    {
        _s3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("accès refusé")
            {
                StatusCode = HttpStatusCode.Forbidden,
                ErrorCode = "InvalidAccessKeyId",
            });

        Assert.False(await Stockage().CanConnectAsync());
    }

    /// <summary>Horloge figée pour vérifier exactement la date de rétention.</summary>
    private sealed class HorlogeFigee(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }
}
