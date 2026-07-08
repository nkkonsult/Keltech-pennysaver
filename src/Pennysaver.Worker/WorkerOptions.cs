namespace Pennysaver.Worker;

/// <summary>Options du worker (section de configuration « Worker »).</summary>
public sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Heure locale de la passe nocturne (format « 02:00:00 »). Défaut : 2 h du matin.</summary>
    public TimeSpan HeureNocturne { get; set; } = TimeSpan.FromHours(2);

    /// <summary>Plafond de taille d'un fichier téléchargé (FEC ou justificatif) bufferisé en mémoire.
    /// Au-delà : téléchargement interrompu, erreur partielle consignée, AUCUNE écriture S3
    /// (pas d'OOM, pas de fichier tronqué). Défaut : 200 Mo.</summary>
    public long MaxTailleFichierOctets { get; set; } = 200L * 1024 * 1024;
}
