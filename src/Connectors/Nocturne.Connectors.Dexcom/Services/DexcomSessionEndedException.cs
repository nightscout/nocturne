using System.Net;
using Nocturne.Connectors.Dexcom.Configurations;

namespace Nocturne.Connectors.Dexcom.Services;

/// <summary>Dexcom Share answered a request with one of the <see cref="DexcomConstants.EndedSessionCodes"/>.</summary>
internal sealed class DexcomSessionEndedException(string code, HttpStatusCode status)
    : HttpRequestException($"HTTP {(int)status} {status}: {code}", null, status);
