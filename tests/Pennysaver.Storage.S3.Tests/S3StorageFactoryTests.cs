using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3.Tests;

public class S3StorageFactoryTests
{
    private static readonly S3ConnectionSettings Reglages = new(
        Endpoint: "http://localhost:9000",
        Region: "fr-par",
        Bucket: "pennysaver-aveia",
        AccessKey: "cle-test",
        Secret: "secret-test",
        PathStyle: true,
        RetentionJours: 30);

    [Fact]
    public void Create_transmet_ServiceURL_PathStyle_et_Region_au_client()
    {
        var stockage = new S3StorageFactory().Create(Reglages);

        var s3 = Assert.IsType<S3Storage>(stockage);
        var client = Assert.IsType<AmazonS3Client>(s3.Client);
        var config = Assert.IsAssignableFrom<AmazonS3Config>(client.Config);

        // Le SDK normalise l'URL avec un « / » final : on compare la forme canonique.
        Assert.Equal("http://localhost:9000", config.ServiceURL?.TrimEnd('/'));
        Assert.True(config.ForcePathStyle);
        Assert.Equal("fr-par", config.AuthenticationRegion);
    }

    [Fact]
    public void Create_configure_les_checksums_en_WHEN_REQUIRED_pour_compat_MinIO()
    {
        var stockage = new S3StorageFactory().Create(Reglages);

        var client = Assert.IsType<AmazonS3Client>(Assert.IsType<S3Storage>(stockage).Client);
        Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, client.Config.RequestChecksumCalculation);
        Assert.Equal(ResponseChecksumValidation.WHEN_REQUIRED, client.Config.ResponseChecksumValidation);
    }

    [Fact]
    public void AddPennysaverS3_enregistre_IStorageFactory_en_singleton()
    {
        var services = new ServiceCollection();

        services.AddPennysaverS3();
        services.AddPennysaverS3(); // idempotent (TryAdd)

        var descripteur = Assert.Single(services, d => d.ServiceType == typeof(IStorageFactory));
        Assert.Equal(ServiceLifetime.Singleton, descripteur.Lifetime);
        Assert.Equal(typeof(S3StorageFactory), descripteur.ImplementationType);
    }
}
