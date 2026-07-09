using System.Text.Json;

namespace Pennysaver.Core.PennyLane;

// ---------- DTOs (formes prouvées par le POC, cf. docs/03-poc-resultats.md) ----------

public sealed record PlCompanySummary(long Id, string? Name);

public sealed record PlFiscalYear(long Id, DateOnly Start, DateOnly Finish, string? Status);

/// <summary>Job d'export FEC. Status observés : "pending" → "ready" (ou "error"/"failed").
/// FileUrl n'apparaît qu'à "ready" et EXPIRE 30 minutes après — télécharger immédiatement.</summary>
public sealed record PlFecExportJob(long Id, string? Status, string? FileUrl);

public sealed record PlAttachment(string? Filename, string? Url);

public sealed record PlLedgerEntry(
    long Id,
    DateOnly? Date,
    string? Label,
    string? InvoiceNumber,
    string? PieceNumber,
    string? Journal,
    PlAttachment? Attachment);

/// <summary>Pagination offset de la Firm API v1 (bascule cursor prévue par PennyLane mi-2026 :
/// isolée ici, seul le client change).</summary>
public sealed record PlPage<T>(IReadOnlyList<T> Items, int? TotalItems, int? CurrentPage, int? TotalPages);

/// <summary>Page à curseur (GED dms/files notamment) : { items, has_more, next_cursor }.</summary>
public sealed record PlCursorPage<T>(IReadOnlyList<T> Items, bool HasMore, string? NextCursor);

/// <summary>Fichier GED (docs/03 §9). Path = arborescence d'origine (« /Dossier annuel/… »).
/// Url = présignée ActiveStorage, expire ~30 min : télécharger dans la foulée, sans Authorization.</summary>
public sealed record PlDmsFile(
    long Id,
    string? Name,
    string? Path,
    long? ParentFolderId,
    string? Url,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

/// <summary>Item de changelog v2. Id = id de la RESSOURCE concernée (pas de l'événement).
/// Operation : "insert" | "update" | "delete" (delete prévu par le modèle, jamais observé sur le compte test).</summary>
public sealed record PlChangelogItem(long Id, string? Operation, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, DateTimeOffset? ProcessedAt);

public sealed record PlChangelogPage(IReadOnlyList<PlChangelogItem> Items, bool HasMore, string? NextCursor);

public static class PlChangelogRessources
{
    public const string CustomerInvoices = "customer_invoices";
    public const string SupplierInvoices = "supplier_invoices";
    public const string Customers = "customers";
    public const string Suppliers = "suppliers";
    public const string LedgerEntryLines = "ledger_entry_lines";
    public const string Transactions = "transactions";

    /// <summary>Les 6 ressources accessibles avec un token Firm (products exclu : 403 scope).</summary>
    public static readonly IReadOnlyList<string> Toutes =
        [CustomerInvoices, SupplierInvoices, Customers, Suppliers, LedgerEntryLines, Transactions];
}

public class PennyLaneApiException(int statusCode, string message) : Exception($"PennyLane HTTP {statusCode} : {message}")
{
    public int StatusCode { get; } = statusCode;
    /// <summary>422 "Start date is too old" sur les changelogs (mur des 28 jours).</summary>
    public bool EstTropAncien => StatusCode == 422;
}

// ---------- Interfaces client ----------

/// <summary>Client Firm API v1 (base /api/external/firm/v1), lié à UN token (limiteur 25 req/5 s par token).</summary>
public interface IFirmV1Client
{
    Task<PlPage<PlCompanySummary>> ListCompaniesPageAsync(int page, int perPage, CancellationToken ct = default);
    Task<IReadOnlyList<PlFiscalYear>> GetFiscalYearsAsync(long companyId, CancellationToken ct = default);
    Task<PlFecExportJob> CreateFecExportAsync(long companyId, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct = default);
    Task<PlFecExportJob> GetFecExportAsync(long companyId, long exportId, CancellationToken ct = default);
    Task<PlPage<PlLedgerEntry>> GetLedgerEntriesPageAsync(long companyId, int page, int perPage, CancellationToken ct = default);
    /// <summary>Snapshot brut d'une ressource de paramétrage : "journals", "ledger_accounts", "bank_accounts".</summary>
    Task<JsonDocument> GetRawAsync(long companyId, string resource, CancellationToken ct = default);
    /// <summary>GED : GET /companies/{id}/dms/files (curseur). Prouvé le 09/07/2026 (docs/03 §9).</summary>
    Task<PlCursorPage<PlDmsFile>> GetDmsFilesPageAsync(long companyId, string? cursor, int limit = 100, CancellationToken ct = default);
    /// <summary>Grand livre analytique : POST /companies/{id}/exports/analytical_general_ledgers
    /// {period_start, period_end} → job asynchrone (même modèle que le FEC), fichier xlsx.</summary>
    Task<PlFecExportJob> CreateAglExportAsync(long companyId, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct = default);
    Task<PlFecExportJob> GetAglExportAsync(long companyId, long exportId, CancellationToken ct = default);
    /// <summary>Télécharge une URL présignée (file_url FEC ou attachment.url) — SANS header Authorization
    /// (prouvé POC). L'URL expire en 30 min : consommer dans la foulée, jamais stocker pour plus tard.</summary>
    Task<Stream> DownloadAsync(string presignedUrl, CancellationToken ct = default);
}

/// <summary>Client Company API v2 (base /api/external/v2), header X-Company-Id obligatoire. Même token Bearer.</summary>
public interface ICompanyV2Client
{
    /// <param name="startDate">Date-time ISO 8601 COMPLET exigé par l'API. Rétention 28 jours pile (≥29 j → 422).</param>
    /// <param name="cursor">Curseur de la page précédente (next_cursor). Prioritaire sur startDate si fourni.</param>
    Task<PlChangelogPage> GetChangelogPageAsync(long companyId, string resource, DateTimeOffset? startDate, string? cursor, CancellationToken ct = default);
}

/// <summary>Fabrique un client lié à un token. Le limiteur de débit est PAR TOKEN (25 req/5 s) :
/// deux clients créés avec le même token partagent le même limiteur.</summary>
public interface IPennyLaneClientFactory
{
    IFirmV1Client CreateFirmV1(string token);
    ICompanyV2Client CreateV2(string token);
}
