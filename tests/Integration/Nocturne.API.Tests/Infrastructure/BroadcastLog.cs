using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// The record changes the API publishes and the legacy treatment events it announces, each as the JSON
/// its records serialize to, so a test can show that a value never left the request in a broadcast.
/// </summary>
public sealed class BroadcastLog
{
    // With the converter the hubs send with.
    private static readonly JsonSerializerOptions Json =
        new() { ReferenceHandler = ReferenceHandler.IgnoreCycles, Converters = { new FiniteDoubleConverter() } };

    private readonly ConcurrentQueue<string> _sent = new();

    public IReadOnlyList<string> Sent => [.. _sent];

    private readonly ConcurrentQueue<string?> _deletedTreatments = new();

    /// <summary>The ids of the legacy treatments clients are told to drop, which <see cref="Sent"/> holds too.</summary>
    public IReadOnlyList<string?> DeletedTreatments => [.. _deletedTreatments];

    private readonly ConcurrentQueue<(string Action, Treatment Treatment)> _served = new();

    /// <summary>What clients of the legacy <c>treatments</c> collection are told of what reads serve, in order; <see cref="Sent"/> holds it too.</summary>
    public IReadOnlyList<(string Action, Treatment Treatment)> Served => [.. _served];

    /// <summary>The ids of the legacy treatments clients are told to add, not to replace.</summary>
    public IReadOnlyList<string?> CreatedTreatments => [.. _served.Where(told => told.Action == "create").Select(told => told.Treatment.Id)];

    public void Clear()
    {
        _served.Clear();
        _sent.Clear();
        _deletedTreatments.Clear();
    }

    private void Record(object? payload) => _sent.Enqueue(JsonSerializer.Serialize(payload, Json));

    /// <summary>Wraps the registered publisher and treatment sink so every call is recorded, then forwarded.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<BroadcastLog>();
        Decorate<IRecordChangePublisher>(services, (sp, inner) =>
            new RecordingPublisher(inner, sp.GetRequiredService<BroadcastLog>()));
        Decorate<IDataEventSink<Treatment>>(services, (sp, inner) =>
            new RecordingTreatmentSink(inner, sp.GetRequiredService<BroadcastLog>()));
    }

    private static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, T> wrap)
        where T : class
    {
        var inner = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(inner);
        services.Add(ServiceDescriptor.Describe(
            typeof(T),
            sp => wrap(sp, (T)(inner.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!))),
            inner.Lifetime));
    }

    private sealed class RecordingPublisher(IRecordChangePublisher inner, BroadcastLog log) : IRecordChangePublisher
    {
        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            foreach (var change in batch.Changes)
                log.Record(new { Type = change.RecordType.Name, change.Created, change.Updated, change.Deleted });
            return inner.PublishAsync(batch, ct);
        }
    }

    private sealed class RecordingTreatmentSink(IDataEventSink<Treatment> inner, BroadcastLog log) : IDataEventSink<Treatment>
    {
        public Task OnCreatedAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default)
        {
            log.Record(items);
            return inner.OnCreatedAsync(items, ct);
        }

        public Task OnCreatedAsync(Treatment item, CancellationToken ct = default)
        {
            log.Record(item);
            return inner.OnCreatedAsync(item, ct);
        }

        public Task OnUpdatedAsync(Treatment item, CancellationToken ct = default)
        {
            log.Record(item);
            return inner.OnUpdatedAsync(item, ct);
        }

        public Task OnServedChangedAsync(
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed,
            CancellationToken ct = default)
        {
            foreach (var item in created.Concat(updated).Concat(removed))
                log.Record(item);
            foreach (var item in removed)
                log._deletedTreatments.Enqueue(item.Id);
            foreach (var (action, items) in new[] { ("delete", removed), ("create", created), ("update", updated) })
                foreach (var item in items)
                    log._served.Enqueue((action, item));
            return inner.OnServedChangedAsync(created, updated, removed, ct);
        }

        public Task OnDeletedAsync(Treatment? item, CancellationToken ct = default)
        {
            log.Record(item);
            return inner.OnDeletedAsync(item, ct);
        }

        public Task OnWrittenAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default)
        {
            log.Record(items);
            return inner.OnWrittenAsync(items, ct);
        }

        public Task OnBulkDeletedAsync(long deletedCount, CancellationToken ct = default) =>
            inner.OnBulkDeletedAsync(deletedCount, ct);
    }
}
