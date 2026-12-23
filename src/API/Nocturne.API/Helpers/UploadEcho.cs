using Nocturne.API.Configuration;
using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Helpers;

/// <summary>The v1 reply to a bulk write that refused a record: <see cref="TreatmentEcho"/> for every other collection.</summary>
public static class UploadEcho
{
    /// <summary>
    /// The written records, with each refused one put back at its position as submitted and carrying
    /// <see cref="TreatmentEcho.RefusalMember"/>. A record left out of <paramref name="written"/> for another reason
    /// moves the ones after it up.
    /// </summary>
    public static object[] InSubmittedOrder<T>(BulkWrite<T> written) where T : class
    {
        var echo = new List<object>(written);
        foreach (var refused in written.Rejected.OrderBy(r => r.Index))
            echo.Insert(Math.Min(refused.Index, echo.Count), Refused(refused.Record, refused.Reason));

        return [.. echo];
    }

    private static JsonObject Refused<T>(T record, string reason)
    {
        var served = NightscoutJsonBody.ToServed(record);
        served[TreatmentEcho.RefusalMember] = reason;
        return served;
    }
}
