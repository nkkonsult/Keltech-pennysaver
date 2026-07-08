using Amazon.Runtime;
using Amazon.S3;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3;

/// <summary>
/// Fabrique un <see cref="S3Storage"/> avec un <see cref="AmazonS3Client"/> configuré pour
/// les S3 non-AWS (MinIO, OVH, Scaleway) : endpoint custom, path-style, et checksums SDK v4
/// ramenés à WHEN_REQUIRED (les checksums CRC par défaut du SDK v4 cassent certains S3 compatibles).
/// </summary>
public sealed class S3StorageFactory : IStorageFactory
{
    public IStorage Create(S3ConnectionSettings settings)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = settings.Endpoint,
            ForcePathStyle = settings.PathStyle,
            AuthenticationRegion = settings.Region,
            // Compat MinIO/OVH/Scaleway : ne calculer/valider les checksums que quand l'opération l'exige.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };

        var credentials = new BasicAWSCredentials(settings.AccessKey, settings.Secret);
        return new S3Storage(new AmazonS3Client(credentials, config), settings);
    }
}
