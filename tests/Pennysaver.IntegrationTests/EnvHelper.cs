using System.Net.Sockets;

namespace Pennysaver.IntegrationTests;

internal static class EnvHelper
{
    /// <summary>Remonte depuis le répertoire de build jusqu'à la racine du repo (présence de .git).</summary>
    public static string? TrouverRacineRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>Lit une variable depuis l'environnement, sinon depuis le .env de la racine du repo.</summary>
    public static string? LireVariable(string nom)
    {
        var env = Environment.GetEnvironmentVariable(nom);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

        var racine = TrouverRacineRepo();
        if (racine is null) return null;
        var envPath = Path.Combine(racine, ".env");
        if (!File.Exists(envPath)) return null;

        foreach (var ligne in File.ReadAllLines(envPath))
        {
            var l = ligne.Trim();
            if (l.StartsWith('#') || !l.Contains('=')) continue;
            var idx = l.IndexOf('=');
            if (l[..idx].Trim() == nom)
                return l[(idx + 1)..].Trim().Trim('"').Trim('\'');
        }
        return null;
    }

    /// <summary>Sonde TCP rapide pour vérifier qu'un service local écoute.
    /// « localhost » est sondé en 127.0.0.1 : les services compose sont bindés loopback IPv4
    /// uniquement, et la résolution ::1 ferait rater la sonde (timeout IPv6 avant repli).</summary>
    public static bool PortOuvert(string host, int port)
    {
        if (host is "localhost") host = "127.0.0.1";
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(host, port).Wait(1000);
        }
        catch
        {
            return false;
        }
    }
}
