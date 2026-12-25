using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>The deduplication modules over one context factory, as the tests build them.</summary>
public static class DeduplicationModules
{
    public static DuplicateLinker Linker(INocturneDbContextFactory contexts) =>
        new(contexts, NullLogger<DuplicateLinker>.Instance);

    public static DuplicateReconciler Reconciler(
        INocturneDbContextFactory contexts, ILogger<DuplicateReconciler>? logger = null,
        IRecordChangePublisher? changes = null, IDeviceEventReactor? reactor = null, IDuplicateLinker? linker = null) =>
        new(contexts, linker ?? Linker(contexts), logger ?? NullLogger<DuplicateReconciler>.Instance, changes, reactor);

    /// <summary>The admin surface for <paramref name="tenantId"/>, as an unclamped caller.</summary>
    public static DeduplicationAdmin Admin(
        INocturneDbContextFactory contexts, Guid tenantId, IRecordChangePublisher? changes = null) =>
        new(contexts, Linker(contexts), Reconciler(contexts), NullLogger<DeduplicationAdmin>.Instance,
            new SettableTenantAccessor(new TenantContext(tenantId, "test", "Test", true, false)),
            new CategoryReadContext(), changes);

    /// <summary>
    /// Requests a full run and runs it to its end, slice after slice, as the job scheduler would.
    /// </summary>
    /// <returns>The run's final status.</returns>
    public static async Task<DeduplicationJobStatus> RunToEndAsync(
        this DeduplicationAdmin admin, CancellationToken ct = default)
    {
        var runId = await admin.StartRunAsync(ct);
        JobCursor? at = null;
        do
        {
            at = await admin.RunAsync(at, ct);
        }
        while (at is not null);

        return (await admin.GetRunStatusAsync(runId, ct))!;
    }

    /// <summary><see cref="RunToEndAsync"/>'s result.</summary>
    public static async Task<DeduplicationResult> RunFullAsync(
        this DeduplicationAdmin admin, CancellationToken ct = default) =>
        (await admin.RunToEndAsync(ct)).Result!;
}
