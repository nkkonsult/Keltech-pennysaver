namespace Pennysaver.Core.Storage;

/// <summary>Paramètres de connexion S3 DÉCHIFFRÉS (en mémoire seulement — jamais persistés tels quels).</summary>
public sealed record S3ConnectionSettings(
    string Endpoint,
    string Region,
    string Bucket,
    string AccessKey,
    string Secret,
    bool PathStyle = true,
    int? RetentionJours = null);

public sealed record StoragePutResult(string Key, long Octets, string? VersionId);

public sealed record TombstoneInfo(string Ressource, long RessourceId, DateTimeOffset SupprimeLeUtc, string? Details);

/// <summary>Stockage objet immuable (S3 Object Lock/WORM + versioning). Une instance = un bucket (un client).</summary>
public interface IStorage
{
    /// <summary>Crée le bucket s'il n'existe pas, avec Object Lock ACTIVÉ + versioning.</summary>
    Task EnsureBucketAsync(CancellationToken ct = default);
    /// <summary>Test de connectivité léger (n'écrit rien). False si credentials/endpoint invalides.</summary>
    Task<bool> CanConnectAsync(CancellationToken ct = default);
    /// <summary>Écrit un objet. Contenu en mémoire (fichiers PennyLane = quelques Ko à quelques Mo,
    /// jamais écrits sur disque). Applique la rétention Object Lock si configurée.</summary>
    Task<StoragePutResult> PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default);
    Task<bool> ExistsAsync(string key, CancellationToken ct = default);
    Task<Stream?> GetAsync(string key, CancellationToken ct = default);
    /// <summary>Suppression côté PennyLane → on pose un marqueur {key}.tombstone.json ;
    /// l'objet d'origine est CONSERVÉ (c'est l'intérêt de la sauvegarde).</summary>
    Task PutTombstoneAsync(string objectKey, TombstoneInfo info, CancellationToken ct = default);
}

public interface IStorageFactory
{
    IStorage Create(S3ConnectionSettings settings);
}

/// <summary>Arborescence S3 (docs/04) : {cabinet}/{dossier}_{plCompanyId}/... Le suffixe PlCompanyId
/// rend le préfixe stable en cas de renommage et unique par dossier.</summary>
public static class StorageKeys
{
    public static string DossierPrefix(string cabinetNom, string dossierNom, long plCompanyId)
        => $"{Slug.Make(cabinetNom)}/{Slug.Make(dossierNom)}_{plCompanyId}";

    public static string Fec(string dossierPrefix, DateOnly start, DateOnly end)
        => $"{dossierPrefix}/{start.Year}/fec_{start:yyyy-MM-dd}_{end:yyyy-MM-dd}.txt";

    /// <summary>Convention docs/03 §3 : {PieceRef}__{invoice}__{tiers}.pdf ("na" si inconnu).</summary>
    public static string Justificatif(string dossierPrefix, string pieceRef, string? invoiceNumber, string? tiers)
        => $"{dossierPrefix}/justificatifs/{Slug.FileName(pieceRef)}__{Slug.FileName(invoiceNumber ?? "na")}__{Slug.FileName(tiers ?? "na")}.pdf";

    public static string Parametrage(string dossierPrefix, string resource)
        => $"{dossierPrefix}/parametrage/{resource}.json";

    public static string Manifest(string dossierPrefix)
        => $"{dossierPrefix}/manifest/pieces_index.csv";

    public static string Tombstone(string objectKey) => objectKey + ".tombstone.json";
}
