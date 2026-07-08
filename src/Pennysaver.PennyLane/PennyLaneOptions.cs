namespace Pennysaver.PennyLane;

/// <summary>Options du client PennyLane. Les URLs de base sont surchargeables (tests) ;
/// les défauts sont les URLs réelles prouvées par le POC (docs/03).</summary>
public sealed class PennyLaneOptions
{
    /// <summary>Base de la Firm API v1 (lecture seule, un token par cabinet).</summary>
    public string FirmBaseUrl { get; set; } = "https://app.pennylane.com/api/external/firm/v1";

    /// <summary>Base de la Company API v2 (changelogs, header X-Company-Id obligatoire).</summary>
    public string V2BaseUrl { get; set; } = "https://app.pennylane.com/api/external/v2";

    /// <summary>Nombre maximal de tentatives face à des 429 consécutifs (retry-after honoré entre deux).</summary>
    public int Max429Tentatives { get; set; } = 5;

    /// <summary>Nombre de RE-tentatives sur 5xx (soit Max5xxRetries + 1 tentatives au total).</summary>
    public int Max5xxRetries { get; set; } = 2;

    /// <summary>Délai de base du backoff 5xx (multiplié par le numéro de tentative).</summary>
    public TimeSpan Retry5xxDelaiBase { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Attente par défaut sur 429 si le header retry-after est absent (3 s observés au POC).</summary>
    public TimeSpan RetryAfterParDefaut { get; set; } = TimeSpan.FromSeconds(3);
}

/// <summary>Noms des HttpClient nommés enregistrés par AddPennysaverPennyLane.</summary>
public static class PennyLaneHttpClientNames
{
    /// <summary>Client des appels API (Firm v1 + Company v2), Authorization par requête.</summary>
    public const string Api = "PennyLane.Api";

    /// <summary>Client des téléchargements d'URLs présignées : SANS Authorization, timeout large (5 min).</summary>
    public const string Download = "PennyLane.Download";
}
