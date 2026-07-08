namespace Pennysaver.Worker;

/// <summary>Options du worker (section de configuration « Worker »).</summary>
public sealed class WorkerOptions
{
    public const string Section = "Worker";

    /// <summary>Heure locale de la passe nocturne (format « 02:00:00 »). Défaut : 2 h du matin.</summary>
    public TimeSpan HeureNocturne { get; set; } = TimeSpan.FromHours(2);
}
