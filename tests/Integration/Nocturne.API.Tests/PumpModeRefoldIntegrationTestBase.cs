using System.Reflection;
using System.Runtime.ExceptionServices;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What the tests of the jobs that rebuild pump-mode spans share: a tenant, pump snapshots stored through the
/// real folds, the spans read back, and a job run as the scheduler runs it.
/// </summary>
public abstract class PumpModeRefoldIntegrationTestBase(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    protected static DateTime AtMillisecond(DateTime at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    protected static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    /// <summary>An AndroidAPS status with the pump's clock at <paramref name="clock"/>, which its source dated <paramref name="sent"/>.</summary>
    /// <remarks>Null for <paramref name="suspended"/> when the status does not say.</remarks>
    protected static DeviceStatus Status(string id, DateTime clock, bool? suspended, DateTime? sent = null, string? mode = null)
    {
        var at = sent ?? clock;
        return new DeviceStatus
        {
            Id = (id + Guid.NewGuid().ToString("N"))[..24],
            CreatedAt = Iso(at),
            Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            Device = "openaps://AndroidAPS",
            Pump = new PumpStatus
            {
                Clock = Iso(clock),
                Status = new PumpStatusDetails { Suspended = suspended, Status = suspended == true ? "suspended" : "normal" },
                PumpMode = mode,
            },
        };
    }

    protected async Task<TenantContext> NewTenantAsync()
    {
        var slug = "refold-" + Guid.NewGuid().ToString("N")[..8];
        var id = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Refold");
        return new TenantContext(id, slug, "Refold", true, false);
    }

    protected async Task StoreStatusesAsync(TenantContext tenant, params DeviceStatus[] statuses)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        await scope.ServiceProvider.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(statuses);
    }

    /// <summary>
    /// <paramref name="job"/> as the scheduler runs it, from <paramref name="cursor"/>, each run resuming from the
    /// cursor the last one left.
    /// </summary>
    /// <returns>How many runs it took, and the cursor of the window the first run found.</returns>
    protected async Task<(int Runs, JobCursor? Window)> RunToDoneAsync(
        IScheduledJob job, TenantContext tenant, JobCursor? cursor = null)
    {
        JobCursor? window = null;
        for (var runs = 1; ; runs++)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(job.Name));
            var outcome = await job.RunAsync(new JobRun(tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome is not JobOutcome.Resumed resumed)
            {
                outcome.Should().Be(JobOutcome.Done);
                return (runs, window);
            }

            resumed.Cursor.Should().NotBeNull("a rebuild with no other still to run never waits");
            cursor = resumed.Cursor;
            window ??= cursor;
        }
    }

    /// <summary>
    /// <paramref name="job"/> as the scheduler runs it, from <paramref name="from"/>, with the first call <paramref name="failsAt"/>
    /// picks out of the span store, the status service or the treatment service thrown once in place of the call, or the
    /// first <paramref name="stopsAfter"/> picks thrown once the call has finished, and the run it threw in retried from
    /// the same cursor after <paramref name="between"/>.
    /// </summary>
    /// <returns>How many resets were made, and the cursor of the run that threw.</returns>
    protected async Task<(int Resets, JobCursor? FailedFrom)> RunFailingOnceAsync(
        IScheduledJob job, TenantContext tenant, Func<MethodInfo, bool> failsAt, Func<MethodInfo, bool>? stopsAfter = null,
        JobCursor? from = null, Func<Task>? between = null)
    {
        var (resets, thrown) = (0, false);
        var cursor = from;
        JobCursor? failedFrom = null;
        while (true)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, tenant, JobScheduler.AuditEndpointOf(job.Name));
            var services = new Intercepting(scope.ServiceProvider, method =>
            {
                if (method.Name == nameof(IStateSpanRepository.ResetPumpModeSpansAsync))
                    resets++;
                return !thrown && failsAt(method);
            }, method => !thrown && stopsAfter?.Invoke(method) == true);
            try
            {
                var outcome = await job.RunAsync(
                    new JobRun(tenant, cursor, thrown ? 1 : 0, services, DateTimeOffset.UtcNow), default);
                if (outcome is not JobOutcome.Resumed resumed)
                {
                    outcome.Should().Be(JobOutcome.Done);
                    break;
                }

                cursor = resumed.Cursor;
            }
            catch (InvalidOperationException) when (!thrown)
            {
                (thrown, failedFrom) = (true, cursor);
                if (between is not null)
                    await between();
            }
        }

        thrown.Should().BeTrue("the run fails once");
        return (resets, failedFrom);
    }

    protected sealed record SpanRow(
        Guid Id, string Category, string State, DateTime Start, DateTime? End, Guid? SupersededBy, DateTime UpdatedAt,
        string? Key, DateTime CreatedAt, DateTime? DeletedAt);

    /// <summary>What a span says apart from its row: a rebuilt span is a new row under the same key.</summary>
    protected static (string? Key, DateTime Start, DateTime? End, bool Superseded) Content(SpanRow row) =>
        (row.Key, row.Start, row.End, row.SupersededBy is not null);

    /// <summary>The tenant's spans, the deleted ones too unless <paramref name="liveOnly"/>, narrowed by <paramref name="filter"/>.</summary>
    protected async Task<List<SpanRow>> ReadSpansAsync(TenantContext tenant, bool liveOnly, string filter = "")
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(
            $"""
            SELECT id, category, state, start_timestamp, end_timestamp, superseded_by_id, updated_at, original_id, created_at,
              deleted_at
            FROM state_spans WHERE tenant_id = @tenant {(liveOnly ? "AND deleted_at IS NULL" : "")} {filter}
            ORDER BY start_timestamp, id
            """,
            r => new SpanRow(
                r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetDateTime(3), Nullable(r, 4),
                r.IsDBNull(5) ? null : r.GetGuid(5), r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetDateTime(8),
                Nullable(r, 9)),
            ("tenant", tenant.TenantId));
    }

    protected static DateTime? Nullable(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);

    /// <summary>
    /// A run's services, whose span store, status service and treatment service tell <paramref name="fail"/> of each
    /// call first and fail the calls it returns true for, and throw once a call <paramref name="stop"/> returns true for
    /// has finished.
    /// </summary>
    private sealed class Intercepting(IServiceProvider inner, Func<MethodInfo, bool> fail, Func<MethodInfo, bool> stop) : IServiceProvider
    {
        public object? GetService(Type serviceType) => inner.GetService(serviceType) switch
        {
            IStateSpanRepository store when serviceType == typeof(IStateSpanRepository) => Failing<IStateSpanRepository>.Wrap(store, fail, stop),
            IDeviceStatusService statuses when serviceType == typeof(IDeviceStatusService) => Failing<IDeviceStatusService>.Wrap(statuses, fail, stop),
            ITreatmentService treatments when serviceType == typeof(ITreatmentService) => Failing<ITreatmentService>.Wrap(treatments, fail, stop),
            var service => service,
        };
    }

    public class Failing<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private Func<MethodInfo, bool> _fail = null!;
        private Func<MethodInfo, bool> _stop = null!;

        public static T Wrap(T inner, Func<MethodInfo, bool> fail, Func<MethodInfo, bool> stop)
        {
            var proxy = Create<T, Failing<T>>();
            var failing = (Failing<T>)(object)proxy;
            failing._inner = inner;
            failing._fail = fail;
            failing._stop = stop;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_fail(targetMethod!))
                throw new InvalidOperationException($"{targetMethod!.Name} fails once");
            try
            {
                if (!_stop(targetMethod!))
                    return targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            // Off the caller's synchronization context, which the wait holds.
            Task.Run(() => (Task)targetMethod!.Invoke(_inner, args)!).GetAwaiter().GetResult();
            throw new InvalidOperationException($"The run stops after {targetMethod!.Name}");
        }
    }
}
