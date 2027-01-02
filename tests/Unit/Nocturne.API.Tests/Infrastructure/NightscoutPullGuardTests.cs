using System.Reflection;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Everything the Nightscout connector writes runs as a <see cref="NightscoutPull"/>, so write-back never
/// sends a pull to the Nightscout it came from, and nothing else runs as one.
/// </summary>
/// <remarks>
/// Every method of every publisher but its listed reads is called through the store a connector holds, so a
/// method added to one is checked unasked, whatever its name. The connector's constructors are read for what
/// else it could write through.
/// <para>
/// It cannot see a store that puts its work on a queue: the mark follows the awaited call, and work another
/// scope runs later announces without it. It cannot see a service the connector takes from an
/// <see cref="IServiceProvider"/> built elsewhere, and it does not judge what a permitted type does.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NightscoutPullGuardTests
{
    /// <remarks>The state store and the keeper of what could not be read hold no record that write-back could send.</remarks>
    private static readonly Type[] Publishers = [.. typeof(IConnectorPublisher).GetProperties()
        .Select(p => p.PropertyType)
        .Where(t => t.IsInterface && t != typeof(IConnectorStateStore) && t != typeof(IUnreadRecordKeeper))];

    /// <summary>What the connector and its sinks may be given. None but the publisher stores a record.</summary>
    private static readonly Type[] GivenToTheConnector =
    [
        typeof(IConnectorPublisher),
        typeof(IRetryDelayStrategy),
        typeof(IConnectorServerResolver<>),
        typeof(IConnectorRegistration<>),
        typeof(IConnectorConfigurationLoader<>),
        typeof(ITenantAccessor),
        // These record what was sent, and announce nothing.
        typeof(IWriteBackSends),
        typeof(IWriteBackSentRecords),
        typeof(IWriteBackSentKeys),
        typeof(IWriteBackSentIds<>),
        typeof(IDecomposedEntryKeys),
        typeof(IDecomposedActivityKeys),
    ];

    /// <summary>Who may say that a write is a pull. A caller of the API must never be among them.</summary>
    private static readonly string[] Markers =
    [
        "src/API/Nocturne.API/Services/ConnectorPublishing/ConnectorStoreFailures.cs: Translated",
        // A change of a duplicate group announces a connector row whose own content nothing changed.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: RaiseEntriesProjectionAsync",
    ];

    /// <summary>A store whose every method notes whether it runs as a pull.</summary>
    public class Noting<TStore> : DispatchProxy
        where TStore : class
    {
        public bool? RanAsPull { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            RanAsPull = NightscoutPull.IsUnderWay;
            var result = targetMethod!.ReturnType.GetGenericArguments().Single();
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [result.IsValueType ? Activator.CreateInstance(result) : null]);
        }
    }

    private static async Task<bool?> RunsAsPullAsync<TStore>(MethodInfo method, string source)
        where TStore : class
    {
        var inner = DispatchProxy.Create<TStore, Noting<TStore>>();
        var arguments = method.GetParameters()
            .Select(p => p.Name == "source" ? source
                : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
            .ToArray();
        await (Task)method.Invoke(ConnectorStoreFailures<TStore>.Over(inner), arguments)!;
        return ((Noting<TStore>)(object)inner).RanAsPull;
    }

    private static Task<bool?> RunsAsPullAsync(Type store, MethodInfo method, string source) =>
        (Task<bool?>)typeof(NightscoutPullGuardTests)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name == nameof(RunsAsPullAsync) && m.IsGenericMethod)
            .MakeGenericMethod(store)
            .Invoke(null, [method, source])!;

    /// <summary>The publishers' reads, which store nothing. Every other method of a publisher is a write.</summary>
    private static readonly string[] Reads =
    [
        $"{nameof(IGlucosePublisher)}.{nameof(IGlucosePublisher.GetStoredEntryIdsAsync)}",
        $"{nameof(IGlucosePublisher)}.{nameof(IGlucosePublisher.GetHeldSensorGlucoseTimesAsync)}",
        $"{nameof(IGlucosePublisher)}.{nameof(IGlucosePublisher.GetHeldSensorGlucoseIdsAsync)}",
        $"{nameof(IGlucosePublisher)}.{nameof(IGlucosePublisher.GetLatestEntryTimestampAsync)}",
        $"{nameof(IGlucosePublisher)}.{nameof(IGlucosePublisher.GetLatestSensorGlucoseTimestampAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetLatestTreatmentTimestampAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetMovedTreatmentPointAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetStoredTreatmentIdsAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetKeptDosesAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetOpenSpanTreatmentsAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetClosedSpanTreatmentsAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetStoredCarbIntakesAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetStoredBolusesAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetStoredBasalInjectionsAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.HasPatientInsulinsAsync)}",
        $"{nameof(IDevicePublisher)}.{nameof(IDevicePublisher.HasPatientDevicesAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetHeldCarbIntakeIdsAsync)}",
        $"{nameof(ITreatmentPublisher)}.{nameof(ITreatmentPublisher.GetDeletedCarbIntakesAsync)}",
        $"{nameof(IDevicePublisher)}.{nameof(IDevicePublisher.GetLatestDeviceStatusTimestampAsync)}",
        $"{nameof(IDevicePublisher)}.{nameof(IDevicePublisher.GetStoredDeviceStatusIdsAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetStoredActivityIdsAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetTakenFoodEntryIdsAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetMealNamesAsStoredAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetLatestActivityTimestampAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetLatestStateSpanTimestampAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetStateSpansKeyedAsync)}",
        $"{nameof(IMetadataPublisher)}.{nameof(IMetadataPublisher.GetTakenStateSpanKeysAsync)}",
        $"{nameof(ICopiedRecords)}.{nameof(ICopiedRecords.GetNewestAsync)}",
        $"{nameof(ICopiedRecords)}.{nameof(ICopiedRecords.GetChangedByPersonAsync)}",
        $"{nameof(ICopiedRecords)}.{nameof(ICopiedRecords.GetHeldAsync)}",
        $"{nameof(ICopiedRecords)}.{nameof(ICopiedRecords.GetLeftWholeAsync)}",
    ];

    private static IEnumerable<(Type Store, MethodInfo Method)> Methods =>
        from store in Publishers
        from method in store.GetMethods()
        select (store, method.IsGenericMethodDefinition ? method.MakeGenericMethod(typeof(Bolus)) : method);

    private static string NameOf((Type Store, MethodInfo Method) method) => $"{method.Store.Name}.{method.Method.Name}";

    private static IEnumerable<(Type Store, MethodInfo Method)> Writes => Methods.Where(m => !Reads.Contains(NameOf(m)));

    [Fact]
    public async Task EveryWriteTheNightscoutConnectorMakes_RunsAsAPull_AndNoOtherConnectorsDoes()
    {
        foreach (var (store, method) in Writes)
        {
            var name = $"{store.Name}.{method.Name}";
            method.GetParameters().Should().Contain(
                p => p.Name == "source" && p.ParameterType == typeof(string),
                "{0} is told from a user's write only by the connector it names", name);
            (await RunsAsPullAsync(store, method, DataSources.NightscoutConnector)).Should().BeTrue("{0} is a pull", name);
            (await RunsAsPullAsync(store, method, DataSources.DexcomConnector)).Should().BeFalse("{0} pulled from elsewhere", name);
        }

        NightscoutPull.IsUnderWay.Should().BeFalse("the mark ends with the write");
    }

    [Fact]
    public void TheScanFindsThePublishersAndTheirWrites()
    {
        Publishers.Should().BeEquivalentTo(
            [typeof(IGlucosePublisher), typeof(ITreatmentPublisher), typeof(IDevicePublisher), typeof(IMetadataPublisher),
            typeof(ICopiedRecords)]);
        Writes.Select(w => w.Method.Name).Should().Contain(
        [
            nameof(IGlucosePublisher.PublishEntriesAsync), nameof(IGlucosePublisher.PublishRecentEntriesAsync),
            nameof(ITreatmentPublisher.PublishTreatmentsAsync), nameof(ITreatmentPublisher.PublishRecentTreatmentsAsync),
            nameof(IDevicePublisher.PublishDeviceStatusAsync), nameof(IDevicePublisher.PublishRecentDeviceStatusAsync),
            nameof(IMetadataPublisher.PublishActivityAsync), nameof(IMetadataPublisher.PublishRecentActivityAsync),
            nameof(IMetadataPublisher.PublishFoodAsync), nameof(IMetadataPublisher.PublishProfilesAsync),
            nameof(ICopiedRecords.CorrectAsync), nameof(ICopiedRecords.DeleteAsync),
        ]);
        Methods.Select(NameOf).Should().Contain(Reads, "a read left on the list after it is gone would let a write of its name go unchecked");
    }

    private static IEnumerable<(string Owner, Type Given)> GivenInTheConnector =>
        from type in typeof(NightscoutConnectorService).Assembly.GetTypes()
        from constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        from parameter in constructor.GetParameters()
        let given = parameter.ParameterType
        where given.IsInterface && (given == typeof(IServiceProvider) || given.Namespace?.StartsWith("Nocturne", StringComparison.Ordinal) == true
            || given.Name == "IServiceScopeFactory")
        select (type.Name, given.IsGenericType ? given.GetGenericTypeDefinition() : given);

    [Fact]
    public void TheNightscoutConnectorWritesThroughNothingButThePublisher()
    {
        GivenInTheConnector.Where(g => !GivenToTheConnector.Contains(g.Given))
            .Select(g => $"{g.Owner} takes {g.Given.Name}").Distinct()
            .Should().BeEmpty(
                "a store the connector reaches past IConnectorPublisher writes without the mark, so write-back "
                + "would send what it pulled straight back; publish through IConnectorPublisher, or list the type "
                + "here when it stores no record");

        GivenToTheConnector.Except(GivenInTheConnector.Select(g => g.Given))
            .Should().BeEmpty("a listed type the connector no longer takes would cover a later one unseen");
    }

    [Fact]
    public void NothingElseSaysThatAWriteIsAPull()
    {
        RepoSources.Src
            .Where(file => file.Text.Contains(nameof(NightscoutPull), StringComparison.Ordinal))
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Where(a => a.Name.Identifier.ValueText == nameof(NightscoutPull.Begin)
                    && a.Expression.ToString().EndsWith(nameof(NightscoutPull), StringComparison.Ordinal))
                .Select(a => $"{file.Path}: {a.Ancestors().OfType<MethodDeclarationSyntax>().Last().Identifier.ValueText}"))
            .Distinct()
            .Should().BeEquivalentTo(
                Markers,
                "a write marked as a pull is never sent back, so a mark a client can reach loses that client's changes");
    }
}
