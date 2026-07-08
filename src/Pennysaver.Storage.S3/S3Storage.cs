using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3;

/// <summary>
/// Implémentation <see cref="IStorage"/> sur S3 (AWS, MinIO, OVH, Scaleway…).
/// Une instance = un bucket (un client). Immuabilité : Object Lock (WORM) + versioning
/// activés à la création du bucket ; rétention COMPLIANCE posée objet par objet si configurée.
/// </summary>
public sealed class S3Storage : IStorage
{
    private static readonly JsonSerializerOptions TombstoneJson = new() { WriteIndented = true };

    private readonly IAmazonS3 _s3;
    private readonly S3ConnectionSettings _settings;
    private readonly TimeProvider _time;

    /// <param name="s3">Client S3 (injectable : le vrai client vient de la factory, les tests passent un mock).</param>
    /// <param name="settings">Paramètres déchiffrés (bucket, rétention…). Jamais persistés.</param>
    /// <param name="timeProvider">Horloge (tests) ; <see cref="TimeProvider.System"/> par défaut.</param>
    public S3Storage(IAmazonS3 s3, S3ConnectionSettings settings, TimeProvider? timeProvider = null)
    {
        _s3 = s3;
        _settings = settings;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Client sous-jacent — exposé en interne pour vérifier la configuration dans les tests.</summary>
    internal IAmazonS3 Client => _s3;

    public async Task EnsureBucketAsync(CancellationToken ct = default)
    {
        if (await BucketExistsAsync(ct).ConfigureAwait(false))
            return; // déjà là : no-op (on ne touche pas à sa config)

        var creation = new PutBucketRequest
        {
            BucketName = _settings.Bucket,
            // Object Lock à la création = versioning + WORM activés d'emblée (exigence sauvegarde immuable).
            ObjectLockEnabledForBucket = true,
        };

        try
        {
            await _s3.PutBucketAsync(creation, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "BucketAlreadyOwnedByYou")
        {
            // Course « déjà créé » (deux passes concurrentes) : le bucket est à nous, tout va bien.
        }
    }

    public async Task<bool> CanConnectAsync(CancellationToken ct = default)
    {
        try
        {
            // Opération légère en lecture seule : n'écrit rien, ne crée rien.
            await _s3.ListBucketsAsync(new ListBucketsRequest(), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false; // credentials/endpoint invalides, service injoignable…
        }
    }

    public async Task<StoragePutResult> PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default)
    {
        // Contenu bufferisé en mémoire (fichiers PennyLane : Ko à quelques Mo) — jamais le disque.
        using var stream = new MemoryStream(content.ToArray(), writable: false);

        var request = new PutObjectRequest
        {
            BucketName = _settings.Bucket,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false, // le using s'en charge
        };

        if (_settings.RetentionJours is int jours)
        {
            // WORM : rétention COMPLIANCE — personne (même admin) ne peut supprimer avant l'échéance.
            request.ObjectLockMode = ObjectLockMode.Compliance;
            request.ObjectLockRetainUntilDate = _time.GetUtcNow().UtcDateTime.AddDays(jours);
            // Les headers Object Lock exigent un digest du contenu (Content-MD5 ou checksum SDK).
            // Avec RequestChecksumCalculation=WHEN_REQUIRED, on le demande explicitement ici.
            request.ChecksumAlgorithm = ChecksumAlgorithm.SHA256;
        }

        var response = await _s3.PutObjectAsync(request, ct).ConfigureAwait(false);
        return new StoragePutResult(key, content.Length, response.VersionId);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        try
        {
            await _s3.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = _settings.Bucket,
                Key = key,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    public async Task<Stream?> GetAsync(string key, CancellationToken ct = default)
    {
        try
        {
            var response = await _s3.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _settings.Bucket,
                Key = key,
            }, ct).ConfigureAwait(false);
            return response.ResponseStream;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    public async Task PutTombstoneAsync(string objectKey, TombstoneInfo info, CancellationToken ct = default)
    {
        // Marqueur de suppression côté PennyLane. L'objet d'origine n'est JAMAIS supprimé :
        // c'est précisément l'intérêt de la sauvegarde.
        var json = JsonSerializer.SerializeToUtf8Bytes(info, TombstoneJson);
        await PutAsync(StorageKeys.Tombstone(objectKey), json, "application/json", ct).ConfigureAwait(false);
    }

    private async Task<bool> BucketExistsAsync(CancellationToken ct)
    {
        try
        {
            await _s3.HeadBucketAsync(new HeadBucketRequest { BucketName = _settings.Bucket }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex) || ex.ErrorCode == "NoSuchBucket")
        {
            return false;
        }
    }

    private static bool IsNotFound(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.NotFound
           || ex.ErrorCode is "NotFound" or "NoSuchKey";
}
