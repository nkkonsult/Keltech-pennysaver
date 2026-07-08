namespace Pennysaver.Core.Entities;

public class Client
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Nom { get; set; } = "";
    public bool Actif { get; set; } = true;
    public DateTimeOffset CreeLeUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<Cabinet> Cabinets { get; set; } = [];
    public S3Config? S3Config { get; set; }
}

public class Cabinet
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }
    public string Nom { get; set; } = "";
    /// <summary>Token PennyLane chiffré (AES-256-GCM via ISecretProtector). Jamais de clair en base.</summary>
    public byte[] TokenChiffre { get; set; } = [];
    public bool Actif { get; set; } = true;
    public List<Dossier> Dossiers { get; set; } = [];
}

public class Dossier
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CabinetId { get; set; }
    public Cabinet? Cabinet { get; set; }
    /// <summary>Id du dossier ("company") côté PennyLane, ex. 100195.</summary>
    public long PlCompanyId { get; set; }
    public string Nom { get; set; } = "";
    public bool Actif { get; set; } = true;
    public DateTimeOffset? DernierBackfillUtc { get; set; }
    public bool BackfillTermine { get; set; }
    /// <summary>Posé par la passe changelog quand des events ledger_entry_lines sont vus :
    /// le prochain backfill re-balaie les ledger_entries (la dédup rend ça bon marché).</summary>
    public bool ResyncPiecesRequis { get; set; }
}

public class S3Config
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "";
    public string Bucket { get; set; } = "";
    public byte[] AccessKeyChiffre { get; set; } = [];
    public byte[] SecretChiffre { get; set; } = [];
    public bool PathStyle { get; set; } = true;
    /// <summary>Rétention Object Lock (mode COMPLIANCE) appliquée à chaque objet. Null = lock activé sans rétention par défaut.</summary>
    public int? RetentionJours { get; set; }
}

public class PieceIndex
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DossierId { get; set; }
    public Dossier? Dossier { get; set; }
    /// <summary>Id de la ledger_entry PennyLane — clé de déduplication avec DossierId.</summary>
    public long PlLedgerEntryId { get; set; }
    public string PieceRef { get; set; } = "";
    public string? InvoiceNumber { get; set; }
    public string? EcritureNum { get; set; }
    public DateOnly? Date { get; set; }
    public string? Journal { get; set; }
    public string? Tiers { get; set; }
    public decimal? Montant { get; set; }
    public string S3Key { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Filename { get; set; } = "";
}

public class Checkpoint
{
    public Guid DossierId { get; set; }
    public Dossier? Dossier { get; set; }
    /// <summary>Voir CheckpointRessources : "ledger_entries", "fec:{fiscalYearId}", "changelog:{resource}".</summary>
    public string Ressource { get; set; } = "";
    public DateTimeOffset? DernierProcessedAtUtc { get; set; }
    public string? DernierCursor { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public enum RunType { Backfill, Diff }
public enum RunStatut { Running, Ok, Ko }

public class RunReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DossierId { get; set; }
    public Dossier? Dossier { get; set; }
    public RunType Type { get; set; }
    public DateTimeOffset DebutUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinUtc { get; set; }
    public RunStatut Statut { get; set; } = RunStatut.Running;
    public int NbPieces { get; set; }
    public long VolumeOctets { get; set; }
    public string? Erreurs { get; set; }
}

public static class CheckpointRessources
{
    public const string LedgerEntries = "ledger_entries";
    public static string Fec(long fiscalYearId) => $"fec:{fiscalYearId}";
    public static string Changelog(string resource) => $"changelog:{resource}";
}
