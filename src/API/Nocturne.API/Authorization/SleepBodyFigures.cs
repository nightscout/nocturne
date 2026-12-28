using Nocturne.API.Extensions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// The heart rate, HRV, blood oxygen and breathing rate of a sleep session. They are read with
/// <see cref="Scope.HeartRateRead"/>, as the reports read them; a caller without it gets the session with these empty.
/// </summary>
internal static class SleepBodyFigures
{
    public static bool MayRead(HttpContext context) =>
        AnalyticsReadScopes.Allows(context.GetGrantedScopes(), Scope.HeartRateRead);

    /// <summary><paramref name="session"/> as this caller may read it.</summary>
    public static SleepSession Shown(HttpContext context, SleepSession session)
    {
        if (MayRead(context))
            return session;

        (session.AvgHeartRate, session.MinHeartRate, session.AvgHrv, session.AvgSpo2, session.AvgBreathRate) =
            (null, null, null, null, null);
        foreach (var sample in session.BiometricSamples ?? [])
            (sample.HeartRate, sample.Hrv, sample.Spo2, sample.RespirationRate) = (null, null, null, null);
        return session;
    }

    /// <summary>
    /// Fills what <paramref name="sent"/> leaves empty with the figures of <paramref name="stored"/>, so a caller
    /// who was not shown them does not erase them by sending the session back.
    /// </summary>
    public static void KeepStored(SleepSession sent, SleepSession stored)
    {
        sent.AvgHeartRate ??= stored.AvgHeartRate;
        sent.MinHeartRate ??= stored.MinHeartRate;
        sent.AvgHrv ??= stored.AvgHrv;
        sent.AvgSpo2 ??= stored.AvgSpo2;
        sent.AvgBreathRate ??= stored.AvgBreathRate;

        var samples = (stored.BiometricSamples ?? []).ToLookup(sample => sample.Timestamp);
        foreach (var sample in sent.BiometricSamples ?? [])
        {
            if (samples[sample.Timestamp].FirstOrDefault() is not { } kept)
                continue;

            sample.HeartRate ??= kept.HeartRate;
            sample.Hrv ??= kept.Hrv;
            sample.Spo2 ??= kept.Spo2;
            sample.RespirationRate ??= kept.RespirationRate;
        }
    }
}
