using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// For a tenant that holds Combo Boluses stored before their extended part was: stores that part of each that kept what it
/// was uploaded with, then tells the owners once how many were added.
/// </summary>
/// <remarks>
/// The migration that requests it makes a row due for every tenant, with the time it ran as the cursor. A bolus a person
/// edited is left as it is: one the audit log names, and one whose dose or duration is no longer the uploaded one, since
/// the log is not kept for ever.
/// A Nightscout connector reads its Combo Boluses again at its next sync
/// (<see cref="ConnectorResumeStateKeys.ComboBolusHistory"/>), so the notice waits for it, at most
/// <see cref="LongestWait"/>, to count both.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Stores the extended part of a Combo Bolus stored without it, as an edit under WriteOrigin.Backfill, which stays local. The bolus gives up the length and split it kept for that part, and a bolus of 0 U and carbs of 0 g beside it are deleted. The upstream document holds the whole Combo Bolus already. The legacy id stays, and the part takes the row id and the kept sends of a bolus of 0 U it replaces.")]
internal sealed class StoreExtendedBolusesJob(
    OwnerNotices ownerNotices, ILogger<StoreExtendedBolusesJob> logger) : IScheduledJob
{
    /// <summary>The name the migration that requests the job writes into <c>job_ledger</c>.</summary>
    internal const string JobName = "store-extended-boluses";

    internal const string NoticeSource = "extended-boluses";

    internal static readonly TimeSpan LongestWait = TimeSpan.FromDays(2);

    private static readonly TimeSpan LookAgainAfter = TimeSpan.FromMinutes(15);

    /// <summary>How often the job runs again for one that fails, before it goes on without it.</summary>
    private const int TriesOfAFailingOne = 3;

    /// <summary>How far a stored dose can be from the uploaded share of the whole when its uploader rounded it.</summary>
    private const double RoundedDose = 0.051;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var since = run.Cursor?.At ?? run.StartedAt;
        await StoreAsync(run, ct);

        if (run.StartedAt - since < LongestWait && await ConnectorStillToReadAsync(run.Services, ct))
            return JobOutcome.Resume(new JobCursor(At: since), run.StartedAt + LookAgainAfter);

        await TellOwnersAsync(run, since, ct);
        return JobOutcome.Done;
    }

    private async Task StoreAsync(JobRun run, CancellationToken ct)
    {
        var keys = run.Services.GetRequiredService<IDecomposedTreatmentKeys>();
        var ids = await keys.GetComboBolusesWithoutExtendedPartAsync(ct);
        var store = run.Services.GetRequiredService<ITreatmentStore>();
        var decomposer = run.Services.GetRequiredService<ITreatmentDecomposer>();
        var stored = 0;
        Exception? failure = null;
        foreach (var id in ids)
        {
            try
            {
                await store.EditAsync(id, async (treatment, token) =>
                {
                    if (ExtendedBolusPart.Of(treatment) is null || !IsAsUploaded(treatment))
                        return new TreatmentEdit(null, Applied: false);

                    var written = await decomposer.EditBatchAsync([treatment], WriteOrigin.Backfill, ct: token);
                    if (written.Rejected.Count > 0)
                        return new TreatmentEdit(null, Applied: false);

                    stored++;
                    return new TreatmentEdit(treatment);
                }, TreatmentWriteMode.Upload, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not store the extended part of a Combo Bolus for tenant {TenantId}", run.RequiredTenant.TenantId);
                failure = ex;
            }
        }

        await keys.KeepSendsOfReplacedBolusesAsync(ct);
        if (ids.Count > 0)
            logger.LogInformation(
                "Stored the extended part of {Stored} of {Found} Combo Boluses for tenant {TenantId}",
                stored, ids.Count, run.RequiredTenant.TenantId);
        if (failure is not null && run.Attempts < TriesOfAFailingOne)
            throw new InvalidOperationException("Not every Combo Bolus could be written.", failure);
    }

    /// <summary>Whether the bolus still has the duration it was uploaded with, and the share of the whole dose given at once.</summary>
    internal static bool IsAsUploaded(Treatment treatment) =>
        treatment.DurationIsUploaded
        && (treatment is not { EnteredInsulin: { } entered, SplitNow: { } now }
            || Math.Abs((treatment.Insulin ?? 0) - entered * now / 100) <= RoundedDose);

    private static async Task<bool> ConnectorStillToReadAsync(IServiceProvider services, CancellationToken ct)
    {
        var configurations = services.GetRequiredService<IConnectorConfigurationRepository>();
        foreach (var source in new[] { DataSources.NightscoutConnector, DataSources.GlurooConnector })
        {
            if (ConnectorMetadataService.GetByDataSourceId(source)?.ConnectorName is { } name
                && await configurations.FindAsync(name, ct) is { } configuration
                && ConnectorEnabledKey.IsEnabled(configuration.ConfigurationJson)
                && !(await configurations.GetResumeStateAsync(name, ct)).ContainsKey(ConnectorResumeStateKeys.ComboBolusHistory))
                return true;
        }

        return false;
    }

    private async Task TellOwnersAsync(JobRun run, DateTimeOffset since, CancellationToken ct)
    {
        if (await run.Services.GetRequiredService<IDecomposedTreatmentKeys>().GetExtendedBolusesAddedAsync(since, ct) is not { } added)
            return;

        var tenantId = run.RequiredTenant.TenantId;
        var notice = new OwnerNotice(
            NoticeSource, "added", InAppNotificationType.DataExtendedBolusesAdded, JobName,
            NotificationLabel.ExtendedBolusesAdded, NotificationUrgency.Info)
        {
            Subtitle = NotificationLabel.ExtendedBolusesAddedSubtitle,
            Metadata = new Dictionary<string, object>
            {
                [NotificationParameters.ExtendedBolusCount] = added.Count,
                [NotificationParameters.FirstMills] = new DateTimeOffset(added.First, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                [NotificationParameters.LastMills] = new DateTimeOffset(added.Last, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            },
        };
        foreach (var owner in await run.Services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenantId, ct))
            await ownerNotices.ReconcileAsync(run.Services, tenantId, owner, notice, clear: false, ct);
    }
}
