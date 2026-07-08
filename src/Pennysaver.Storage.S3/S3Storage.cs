using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Pennysaver.Core.Storage;

namespace Pennysaver.Storage.S3;

/// <summary>
/// Implémentation <see cref="IStorage"/> sur S3 (AWS, MinIO, OVH, Scaleway…).
/// Une instance = un bucket (un client). Immuabilité : Object Lock (WORM) + versioning
/// activés à la création du bucket ; rétention COMPLIANCE posée objet par objet si configurée,
/// doublée d'une rétention par défaut au niveau du bucket (défense en profondeur).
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
        {
            // Bucket pré-existant : refuser s'il n'a pas Object Lock. Sans lui, aucune immuabilité,
            // et AWS S3 rejette (400) tout put portant des paramètres de rétention.
            await VerifierObjectLockActifAsync(ct).ConfigureAwait(false);
            return;
        }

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

        if (_settings.RetentionJours is int jours)
        {
            // Défense en profondeur : rétention COMPLIANCE PAR DÉFAUT au niveau du bucket.
            // Tout put futur qui omettrait les en-têtes Object Lock hériterait quand même
            // de la rétention. Posé aussi après une course (idempotent).
            await _s3.PutObjectLockConfigurationAsync(new PutObjectLockConfigurationRequest
            {
                BucketName = _settings.Bucket,
                ObjectLockConfiguration = new ObjectLockConfiguration
                {
                    ObjectLockEnabled = ObjectLockEnabled.Enabled,
                    Rule = new ObjectLockRule
                    {
                        DefaultRetention = new DefaultRetention
                        {
                            Mode = ObjectLockRetentionMode.Compliance,
                            Days = jours,
                        },
                    },
                },
            }, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> CanConnectAsync(CancellationToken ct = default)
    {
        try
        {
            // HeadBucket sur LE bucket configuré : valide credentials + endpoint + bucket, et marche
            // avec des credentials scopés au bucket (ListBuckets répondrait 403 → faux négatif).
            await _s3.HeadBucketAsync(new HeadBucketRequest { BucketName = _settings.Bucket }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex) || ex.ErrorCode == "NoSuchBucket")
        {
            return true; // connectivité OK : le bucket n'existe pas encore, EnsureBucketAsync le créera
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false; // credentials/endpoint invalides, accès refusé, service injoignable…
        }
    }

    public async Task<StoragePutResult> PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default)
    {
        // Contenu bufferisé en mémoire (fichiers PennyLane : Ko à quelques Mo) — jamais le disque.
        // Pas de copie : on réutilise le tableau sous-jacent du ReadOnlyMemory quand il est accessible.
        if (!MemoryMarshal.TryGetArray(content, out ArraySegment<byte> segment))
            segment = new ArraySegment<byte>(content.ToArray());
        using var stream = new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);

        var request = new PutObjectRequest
        {
            BucketName = _settings.Bucket,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
            AutoCloseStream = false, // le using s'en charge
            // Intégrité de bout en bout : checksum SHA-256 TOUJOURS posé (le contenu est déjà en mémoire,
            // le calcul est marginal). C'est aussi le digest qu'exigent les en-têtes Object Lock.
            // Ne PAS poser ChecksumAlgorithm : avec RequestChecksumCalculation=WHEN_REQUIRED, le SDK
            // émettrait x-amz-sdk-checksum-algorithm SANS valeur de checksum → 400 sur AWS S3 réel.
            ChecksumSHA256 = Convert.ToBase64String(SHA256.HashData(content.Span)),
        };

        if (_settings.RetentionJours is int jours)
        {
            // WORM : rétention COMPLIANCE — personne (même admin) ne peut supprimer avant l'échéance.
            request.ObjectLockMode = ObjectLockMode.Compliance;
            request.ObjectLockRetainUntilDate = _time.GetUtcNow().UtcDateTime.AddDays(jours);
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
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // Sémantique S3 standard : 403 sur HeadBucket = le bucket existe mais la policy n'accorde
            // pas s3:ListBucket. Les puts, eux, peuvent marcher → ne pas tenter de PutBucket ni échouer.
            return true;
        }
    }

    /// <summary>Vérifie qu'un bucket pré-existant a bien Object Lock activé. Lève si le lock est
    /// absent/désactivé ; tolère les cas indéterminés (403, réseau) pour ne pas bloquer à tort.</summary>
    private async Task VerifierObjectLockActifAsync(CancellationToken ct)
    {
        GetObjectLockConfigurationResponse reponse;
        try
        {
            reponse = await _s3.GetObjectLockConfigurationAsync(new GetObjectLockConfigurationRequest
            {
                BucketName = _settings.Bucket,
            }, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "ObjectLockConfigurationNotFoundError" or "InvalidRequest")
        {
            // « Pas de configuration Object Lock » (AWS : ObjectLockConfigurationNotFoundError ;
            // certaines implémentations : InvalidRequest) → bucket créé sans lock, inutilisable ici.
            throw ErreurBucketSansObjectLock(ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Indéterminé (403 credentials scopés, réseau…) : on tolère — bloquer ici serait pire
            // que de laisser les puts trancher.
            return;
        }

        if (reponse.ObjectLockConfiguration?.ObjectLockEnabled != ObjectLockEnabled.Enabled)
            throw ErreurBucketSansObjectLock();
    }

    private InvalidOperationException ErreurBucketSansObjectLock(Exception? cause = null) => new(
        $"Le bucket « {_settings.Bucket} » existe mais n'a pas Object Lock activé : la sauvegarde n'y serait pas "
        + "immuable et AWS S3 rejette les écritures avec rétention. Supprimez-le et laissez PennySaver le créer, "
        + "ou utilisez un autre nom de bucket.", cause);

    private static bool IsNotFound(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.NotFound
           || ex.ErrorCode is "NotFound" or "NoSuchKey";
}
