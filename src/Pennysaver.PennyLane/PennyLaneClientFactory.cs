using Microsoft.Extensions.Options;
using Pennysaver.Core.PennyLane;

namespace Pennysaver.PennyLane;

/// <summary>Fabrique des clients PennyLane liés à un token. Le limiteur vient du registre
/// partagé : Firm v1 et Company v2 créés avec le MÊME token partagent le MÊME limiteur.</summary>
public sealed class PennyLaneClientFactory(
    IHttpClientFactory httpClientFactory,
    ITokenRateLimiterRegistry limiteurs,
    IOptions<PennyLaneOptions> options) : IPennyLaneClientFactory
{
    public IFirmV1Client CreateFirmV1(string token) => new FirmV1Client(
        httpClientFactory.CreateClient(PennyLaneHttpClientNames.Api),
        httpClientFactory.CreateClient(PennyLaneHttpClientNames.Download),
        token,
        limiteurs.GetLimiter(token),
        options.Value);

    public ICompanyV2Client CreateV2(string token) => new CompanyV2Client(
        httpClientFactory.CreateClient(PennyLaneHttpClientNames.Api),
        token,
        limiteurs.GetLimiter(token),
        options.Value);
}
