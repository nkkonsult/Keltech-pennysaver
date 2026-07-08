namespace Pennysaver.Worker.Tests;

public class NightlySchedulerTests
{
    [Theory]
    // Avant 2 h → aujourd'hui à 2 h.
    [InlineData("2026-07-08T01:00:00+02:00", "2026-07-08T02:00:00+02:00")]
    [InlineData("2026-07-08T00:00:00+02:00", "2026-07-08T02:00:00+02:00")]
    [InlineData("2026-07-08T01:59:59+02:00", "2026-07-08T02:00:00+02:00")]
    // À 2 h pile ou après → demain à 2 h (échéance STRICTEMENT future).
    [InlineData("2026-07-08T02:00:00+02:00", "2026-07-09T02:00:00+02:00")]
    [InlineData("2026-07-08T02:00:01+02:00", "2026-07-09T02:00:00+02:00")]
    [InlineData("2026-07-08T14:30:00+02:00", "2026-07-09T02:00:00+02:00")]
    [InlineData("2026-07-08T23:59:59+02:00", "2026-07-09T02:00:00+02:00")]
    public void Prochaine_echeance_a_2h_du_matin(string maintenant, string attendu)
    {
        var resultat = NightlySchedulerHostedService.ProchaineEcheance(
            DateTimeOffset.Parse(maintenant), TimeSpan.FromHours(2));
        Assert.Equal(DateTimeOffset.Parse(attendu), resultat);
    }

    [Fact]
    public void Prochaine_echeance_respecte_l_heure_configuree()
    {
        var resultat = NightlySchedulerHostedService.ProchaineEcheance(
            DateTimeOffset.Parse("2026-07-08T10:00:00+00:00"), TimeSpan.FromHours(23));
        Assert.Equal(DateTimeOffset.Parse("2026-07-08T23:00:00+00:00"), resultat);
    }
}
