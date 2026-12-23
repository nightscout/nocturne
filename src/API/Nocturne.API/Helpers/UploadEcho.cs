using Nocturne.API.Configuration;
using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Helpers;

/// <summary>The reply to a bulk write that refused a record: <see cref="TreatmentEcho"/> for every other collection.</summary>
public static class UploadEcho
{
    /// <summary>
    /// The written records as <paramref name="serve"/> gives them, by default as v1 serves them, with each refused one
    /// put back as submitted, carrying <see cref="TreatmentEcho.RefusalMember"/>. It stands at its submitted position
    /// when the write answers the other records in submission order and leaves none out, which the v1 activity write
    /// does not promise.
    /// </summary>
    public static object[] InSubmittedOrder<T>(BulkWrite<T> written, Func<T, object>? serve = null) where T : class
    {
        List<object> echo = [.. serve is null ? written : written.Select(serve)];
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
