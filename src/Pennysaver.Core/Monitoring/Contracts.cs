using Pennysaver.Core.Entities;

namespace Pennysaver.Core.Monitoring;

public enum AlerteNiveau { Aucune, Orange, Rouge }

/// <summary>Seuils d'alerte du trou changelog (mur serveur à 28 jours, docs/03 §7.4).</summary>
public static class SeuilsAlerte
{
    public const int TrouChangelogOrangeJours = 21;
    public const int TrouChangelogRougeJours = 28;
    public const int EchecsConsecutifsAlerte = 2;
}

public sealed record DossierEtat(
    Guid ClientId, string ClientNom,
    Guid CabinetId, string CabinetNom,
    Guid DossierId, string DossierNom, long PlCompanyId,
    bool BackfillTermine,
    DateTimeOffset? DernierRunUtc, RunStatut? DernierRunStatut, RunType? DernierRunType,
    int NbPieces, long VolumeOctets,
    DateTimeOffset? DernierChangelogUtc,
    int EchecsConsecutifs,
    AlerteNiveau Alerte, string? AlerteMessage);

public sealed record ErreurRecente(DateTimeOffset QuandUtc, Guid DossierId, string DossierNom, string ClientNom, string Message);

public interface IMonitoringQueries
{
    Task<IReadOnlyList<DossierEtat>> GetEtatsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ErreurRecente>> GetErreursRecentesAsync(int max = 50, CancellationToken ct = default);
}
