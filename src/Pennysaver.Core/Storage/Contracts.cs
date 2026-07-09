namespace Pennysaver.Core.Storage;

/// <summary>Paramètres de connexion S3 DÉCHIFFRÉS (en mémoire seulement — jamais persistés tels quels).</summary>
public sealed record S3ConnectionSettings(
    string Endpoint,
    string Region,
    string Bucket,
    string AccessKey,
    string Secret,
    bool PathStyle = true,
    int? RetentionJours = null)
{
    // Le ToString généré d'un record positionnel sérialiserait AccessKey/Secret en clair
    // (fuite dès qu'un appelant logge l'objet) : on les omet volontairement.
    public override string ToString()
        => $"S3ConnectionSettings {{ Endpoint = {Endpoint}, Region = {Region}, Bucket = {Bucket}, PathStyle = {PathStyle}, RetentionJours = {RetentionJours} }}";
}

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
        => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{dossierPrefix}/{start.Year}/fec_{start:yyyy-MM-dd}_{end:yyyy-MM-dd}.txt");

    /// <summary>Convention dérivée de docs/03 §3 : {PieceRef}__{invoice}__{plLedgerEntryId}{ext}.
    /// L'id d'écriture (unique par construction) remplace le tiers (indisponible en V1) : deux pièces
    /// distinctes ne peuvent plus entrer en collision de clé. L'extension suit le fichier d'origine
    /// (les justificatifs ne sont pas tous des PDF : scans jpg/png), fallback .pdf.</summary>
    public static string Justificatif(string dossierPrefix, string pieceRef, string? invoiceNumber, long plLedgerEntryId, string? filename)
    {
        var ext = Path.GetExtension(filename ?? "");
        if (string.IsNullOrEmpty(ext) || ext.Length > 10) ext = ".pdf";
        return $"{dossierPrefix}/justificatifs/{Slug.FileName(pieceRef)}__{Slug.FileName(invoiceNumber ?? "na")}__{plLedgerEntryId}{ext.ToLowerInvariant()}";
    }

    /// <summary>Content-Type d'un justificatif selon son extension d'origine.</summary>
    public static string JustificatifContentType(string? filename) =>
        Path.GetExtension(filename ?? "").ToLowerInvariant() switch
        {
            ".pdf" or "" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };

    public static string Parametrage(string dossierPrefix, string resource)
        => $"{dossierPrefix}/parametrage/{resource}.json";

    /// <summary>Grand livre analytique d'un exercice (xlsx, export natif PennyLane).</summary>
    public static string GrandLivre(string dossierPrefix, DateOnly start, DateOnly end)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{dossierPrefix}/{start.Year}/grand_livre_{start:yyyy-MM-dd}_{end:yyyy-MM-dd}.xlsx");

    /// <summary>Fichier GED : miroir de l'arborescence d'origine sous ged/, nom suffixé par l'id
    /// PennyLane (unicité par construction). Extension héritée du nom ou de l'URL, fallback .bin.</summary>
    public static string Ged(string dossierPrefix, string? gedPath, string? name, long plFileId, string? urlPourExtension)
    {
        var segments = (gedPath ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Slug.Make).Where(s => s.Length > 0);
        var dossierGed = string.Join('/', segments);
        var ext = Path.GetExtension(name ?? "");
        if (string.IsNullOrEmpty(ext))
        {
            var urlPath = urlPourExtension?.Split('?')[0] ?? "";
            ext = Path.GetExtension(urlPath);
        }
        if (string.IsNullOrEmpty(ext) || ext.Length > 10) ext = ".bin";
        var baseName = Slug.FileName(Path.GetFileNameWithoutExtension(name ?? "") is { Length: > 0 } n ? n : "fichier");
        var prefixe = dossierGed.Length > 0 ? $"{dossierPrefix}/ged/{dossierGed}" : $"{dossierPrefix}/ged";
        return $"{prefixe}/{baseName}__{plFileId}{ext.ToLowerInvariant()}";
    }

    public static string GedManifest(string dossierPrefix)
        => $"{dossierPrefix}/manifest/ged_index.csv";

    public static string Manifest(string dossierPrefix)
        => $"{dossierPrefix}/manifest/pieces_index.csv";

    public static string Tombstone(string objectKey) => objectKey + ".tombstone.json";
}
