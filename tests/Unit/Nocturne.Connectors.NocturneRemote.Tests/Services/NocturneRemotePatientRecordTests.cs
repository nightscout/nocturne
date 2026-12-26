using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.NocturneRemote.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

/// <summary>
/// The patient insulins and devices of the remote: copied before the records that refer to them, referred to by the
/// copies' ids, and left out of a good sync when the token has no right to read them.
/// </summary>
public class NocturneRemotePatientRecordTests
{
    private static readonly Guid Insulin = Guid.Parse("0199aaaa-0000-7000-8000-000000000001");
    private static readonly Guid Pump = Guid.Parse("0199aaaa-0000-7000-8000-000000000002");
    private static readonly Guid Gone = Guid.Parse("0199aaaa-0000-7000-8000-000000000003");

    private readonly Remote _remote = new();
    private readonly CancellationTokenSource _run = new();
    private readonly StoringConnectorPublisher _publisher;
    private bool _stateFails;
    private readonly NocturneRemoteConnectorConfiguration _config = new()
    {
        Url = "https://remote.example",
        AccessToken = "direct-grant-token",
        MaxRetryAttempts = 1,
    };

    public NocturneRemotePatientRecordTests() =>
        _publisher = new StoringConnectorPublisher(new InMemoryConnectorStateStore
        {
            BeforeRead = _ =>
            {
                if (_stateFails)
                    throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
            },
        });

    private Task<SyncResult> SyncAsync(params SyncDataType[] types) =>
        new NocturneRemoteConnectorService(
            new HttpClient(_remote),
            Mock.Of<IConnectorServerResolver<NocturneRemoteConnectorConfiguration>>(),
            NullLogger<NocturneRemoteConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new RecordLookups(),
            Mock.Of<ITenantAccessor>(),
            TimeProvider.System,
            _publisher)
        .SyncDataAsync(new SyncRequest { DataTypes = [.. types] }, _config, _run.Token);

    private List<T> Stored<T>() => [.. _publisher.Stored.Values.OfType<T>()];

    private List<string> NotPermitted() =>
        ConnectorTypesNotPermitted.FromStored(_publisher.State.VendorAsync(
            "nocturne-remote-connector", ConnectorTypesNotPermitted.VendorStateKey).Result);

    [Fact]
    public async Task ADoseRefersToTheCopiesOfItsInsulinAndPump()
    {
        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().Contain(SyncDataType.PatientInsulins, 1).And.Contain(SyncDataType.PatientDevices, 1);
        _publisher.CopiedInsulins.Values.Should().ContainSingle().Which.Notes.Should().Be("pump only");
        var bolus = Stored<Bolus>().Should().ContainSingle().Subject;
        bolus.InsulinContext!.PatientInsulinId.Should().Be(StoringConnectorPublisher.CopyIdOf(Insulin));
        bolus.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
        _remote.Asked(NocturneRemoteConstants.PatientInsulins).Should().BeLessThan(_remote.Asked(NocturneRemoteConstants.Boluses));
        _remote.Asked(NocturneRemoteConstants.PatientDevices).Should().BeLessThan(_remote.Asked(NocturneRemoteConstants.Boluses));
    }

    [Fact]
    public async Task ATempBasalRefersToTheCopiesOfItsInsulinAndPump()
    {
        (await SyncAsync(SyncDataType.TempBasals)).Success.Should().BeTrue();

        var basal = Stored<TempBasal>().Should().ContainSingle().Subject;
        basal.InsulinContext!.PatientInsulinId.Should().Be(StoringConnectorPublisher.CopyIdOf(Insulin));
        basal.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
    }

    /// <summary>
    /// The store can hold the change of a device whose records were not given to it yet, and compares only with what it
    /// holds, so the next sync has to name the device as unfinished.
    /// </summary>
    [Fact]
    public async Task ADeviceWhosePublishFailedIsNamedAsUnfinishedUntilOneSucceeds()
    {
        await SyncAsync(SyncDataType.PatientDevices);
        _publisher.FailDevices = true;
        (await SyncAsync(SyncDataType.PatientDevices)).Success.Should().BeFalse();
        await SyncAsync(SyncDataType.PatientDevices);
        _publisher.FailDevices = false;
        await SyncAsync(SyncDataType.PatientDevices);
        await SyncAsync(SyncDataType.PatientDevices);

        _publisher.UnfinishedDevices.Select(ids => ids.Contains(Pump)).Should().Equal(false, false, true, true, false);
    }

    [Fact]
    public async Task ACancelledDevicePublishLeavesTheDeviceUnfinished()
    {
        _publisher.DuringDevices = () =>
        {
            _run.Cancel();
            _run.Token.ThrowIfCancellationRequested();
        };
        var cancelled = () => SyncAsync(SyncDataType.PatientDevices);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        (await UnfinishedAsync()).Should().Contain(Pump.ToString());
    }

    [Fact]
    public async Task AnEmptyAnswerLeavesADeviceUnfinished()
    {
        _publisher.FailDevices = true;
        await SyncAsync(SyncDataType.PatientDevices);
        _publisher.FailDevices = false;
        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.OK, "[]");

        await SyncAsync(SyncDataType.PatientDevices);

        (await UnfinishedAsync()).Should().Contain(Pump.ToString());
    }

    private async Task<string?> UnfinishedAsync() => (await _publisher.State.VendorAsync(
        "nocturne-remote-connector", NocturneRemoteConnectorService.UnfinishedDevicesKey))?.ToJsonString();

    [Fact]
    public async Task WhenTheIdsOfTheCopiesCannotBeReadTheDosesWaitAlthoughTheTenantHasInsulins()
    {
        _publisher.HasOwnPatientRows = true;
        _stateFails = true;

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Errors.Should().Contain(e => e.StartsWith("Boluses wait"));
        _remote.Paths.Should().NotContain(NocturneRemoteConstants.Boluses);
    }

    [Fact]
    public async Task AfterAFailedDevicePublishADoseStillRefersToTheCopyWhileTheDevicesCannotBeRead()
    {
        await SyncAsync(SyncDataType.PatientDevices);
        _publisher.FailDevices = true;
        await SyncAsync(SyncDataType.PatientDevices);
        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.InternalServerError, "");

        await SyncAsync(SyncDataType.Boluses);

        Stored<Bolus>().Should().ContainSingle().Which.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
    }

    [Fact]
    public async Task WhenTheCopiedInsulinsCannotBeToldTheDosesWaitAlthoughTheTenantHasInsulins()
    {
        await SyncAsync(SyncDataType.PatientInsulins);
        _publisher.FailInsulins = true;

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Errors.Should().Contain(e => e.StartsWith("Boluses wait"));
        _remote.Paths.Should().NotContain(NocturneRemoteConstants.Boluses);
    }

    [Fact]
    public async Task AReadingOfADeviceCopiedBeforeIsStoredBeforeTheRemoteIsAskedForItsDevices()
    {
        await SyncAsync(SyncDataType.PatientDevices);
        _remote.Paths.Clear();
        _remote.GlucoseDevice = Pump;
        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.InternalServerError, "");
        _remote.OnRequest = path =>
        {
            if (path == NocturneRemoteConstants.PatientDevices)
                Stored<SensorGlucose>().Should().ContainSingle("a slow list must not keep a reading back");
        };

        await SyncAsync(SyncDataType.Glucose, SyncDataType.Boluses);

        _remote.Paths.Should().Contain(NocturneRemoteConstants.PatientDevices);
        Stored<SensorGlucose>().Should().ContainSingle().Which.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
    }

    /// <summary>The connector was removed and set up again, or the ids could not be stored: the devices are still copies.</summary>
    [Fact]
    public async Task AReadingWaitsForTheDevicesWhenItIsNotKnownWhetherTheyAreCopied()
    {
        await SyncAsync(SyncDataType.PatientDevices);
        await _publisher.State.ClearAsync("nocturne-remote-connector", ConnectorStateSlots.Vendor);
        _remote.GlucoseDevice = Pump;

        await SyncAsync(SyncDataType.Glucose);

        Stored<SensorGlucose>().Should().ContainSingle().Which.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
    }

    /// <summary>No copy can come of it for these, so the reading is stored before the remote is asked.</summary>
    [Theory]
    [InlineData("devices of its own")]
    [InlineData("no right to read them")]
    [InlineData("a copy the person deleted")]
    public async Task AReadingWaitsForNoDevicesWhereNoneIsCopied(string tenant)
    {
        if (tenant == "devices of its own")
            _publisher.HasOwnPatientRows = true;
        if (tenant == "no right to read them")
            _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.Forbidden, "");
        await SyncAsync(SyncDataType.PatientDevices);
        if (tenant == "a copy the person deleted")
            _publisher.CopiedDevices.Clear();
        _remote.GlucoseDevice = Pump;
        _remote.OnRequest = path =>
        {
            if (path is NocturneRemoteConstants.PatientDevices or NocturneRemoteConstants.PatientInsulins)
                Stored<SensorGlucose>().Should().ContainSingle("a slow list must not keep a reading back");
        };

        await SyncAsync(SyncDataType.Glucose, SyncDataType.Boluses);

        Stored<SensorGlucose>().Should().ContainSingle().Which.PatientDeviceId.Should().BeNull();
    }

    [Fact]
    public async Task AReadingOfADeviceWithNoCopyHasTheDevicesCopiedFirst_AndDoesNotWaitForTheInsulins()
    {
        _remote.GlucoseDevice = Pump;
        _remote.OnRequest = path =>
        {
            if (path == NocturneRemoteConstants.PatientInsulins)
                Stored<SensorGlucose>().Should().ContainSingle();
        };

        (await SyncAsync(SyncDataType.Glucose, SyncDataType.Boluses)).Success.Should().BeTrue();

        Stored<SensorGlucose>().Should().ContainSingle().Which.PatientDeviceId.Should().Be(StoringConnectorPublisher.CopyIdOf(Pump));
        _remote.Paths.Count(path => path == NocturneRemoteConstants.PatientDevices).Should().Be(1);
    }

    [Fact]
    public async Task ADoseOfAPumpWithNoCopyRefersToNoneAndOneOfAnInsulinNotListedKeepsTheIdOfItsCopy()
    {
        _remote.Bolus = (Gone, Gone);

        await SyncAsync(SyncDataType.Boluses);

        var bolus = Stored<Bolus>().Should().ContainSingle().Subject;
        bolus.PatientDeviceId.Should().BeNull("a device id is a foreign key");
        bolus.InsulinContext!.PatientInsulinId.Should().Be(StoringConnectorPublisher.CopyIdOf(Gone),
            "an empty id would have the publish add the insulin a second time");
    }

    [Fact]
    public async Task ADoseWithNoInsulinIdKeepsNone()
    {
        _remote.Bolus = (Guid.Empty, Pump);

        await SyncAsync(SyncDataType.Boluses);

        Stored<Bolus>().Should().ContainSingle().Which.InsulinContext!.PatientInsulinId.Should().BeEmpty();
    }

    [Fact]
    public async Task ATenantWithRowsOfItsOwnRefersToNoneOfTheRemotes()
    {
        _publisher.HasOwnPatientRows = true;

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeTrue();
        result.ItemsSynced.Should().NotContainKey(SyncDataType.PatientInsulins);
        var bolus = Stored<Bolus>().Should().ContainSingle().Subject;
        bolus.InsulinContext!.PatientInsulinId.Should().BeEmpty();
        bolus.PatientDeviceId.Should().BeNull();
    }

    [Theory]
    [InlineData(SyncDataType.Glucose, false, true)]
    [InlineData(SyncDataType.Boluses, true, true)]
    [InlineData(SyncDataType.TempBasals, true, true)]
    [InlineData(SyncDataType.BasalInjections, true, true)]
    [InlineData(SyncDataType.DeviceEvents, false, true)]
    [InlineData(SyncDataType.Notes, false, false)]
    [InlineData(SyncDataType.PatientInsulins, true, false)]
    [InlineData(SyncDataType.PatientDevices, false, true)]
    public async Task ARunReadsOnlyTheRowsItsTypesReferTo(SyncDataType type, bool insulins, bool devices)
    {
        (await SyncAsync(type)).Success.Should().BeTrue();

        _remote.Paths.Contains(NocturneRemoteConstants.PatientInsulins).Should().Be(insulins);
        _remote.Paths.Contains(NocturneRemoteConstants.PatientDevices).Should().Be(devices);
    }

    [Fact]
    public async Task ALaterSyncSaysWhichRowsWereCopiedBeforeSoAReplacedListIsFollowed()
    {
        await SyncAsync(SyncDataType.PatientInsulins);
        _publisher.HasOwnPatientRows = true;
        _remote.InsulinId = Gone;

        await SyncAsync(SyncDataType.PatientInsulins);

        _publisher.CopiedInsulins.Keys.Should().BeEquivalentTo(
            [StoringConnectorPublisher.CopyIdOf(Insulin), StoringConnectorPublisher.CopyIdOf(Gone)]);
    }

    [Fact]
    public async Task WhenTheInsulinsFailForATenantWithNone_TheDosesWaitAndTheOtherTypesSync()
    {
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.InternalServerError, "");

        var result = await SyncAsync(SyncDataType.Boluses, SyncDataType.BasalInjections, SyncDataType.Notes);

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(e => e.StartsWith("Boluses wait")).And.Contain(e => e.StartsWith("BasalInjections wait"));
        _remote.Paths.Should().NotContain([NocturneRemoteConstants.Boluses, NocturneRemoteConstants.BasalInjections])
            .And.Contain(NocturneRemoteConstants.Notes);

        _remote.Answers.Clear();
        (await SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();
        Stored<Bolus>().Should().ContainSingle().Which.InsulinContext!.PatientInsulinId
            .Should().Be(StoringConnectorPublisher.CopyIdOf(Insulin));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheInsulinsFailForATenantThatHasSome_TheDosesDoNotWait(bool own)
    {
        _publisher.HasOwnPatientRows = own;
        if (!own)
            await SyncAsync(SyncDataType.PatientInsulins);
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.InternalServerError, "");

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeFalse();
        Stored<Bolus>().Should().ContainSingle().Which.InsulinContext!.PatientInsulinId
            .Should().Be(own ? Guid.Empty : StoringConnectorPublisher.CopyIdOf(Insulin));
    }

    [Fact]
    public async Task ARowWithNoIdIsLeftOut()
    {
        _remote.InsulinId = Guid.Empty;

        (await SyncAsync(SyncDataType.PatientInsulins)).Success.Should().BeTrue();

        _publisher.CopiedInsulins.Should().BeEmpty();
    }

    [Fact]
    public async Task ARemoteWithNoPatientRecordEndpointIsReadWithoutIt()
    {
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.NotFound, "");
        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.NotFound, "");

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeTrue();
        result.TypesNotPermitted.Should().BeEmpty();
        Stored<Bolus>().Should().ContainSingle();
    }

    [Fact]
    public async Task ANotFoundPageOfAProxyIsAFailure()
    {
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.NotFound, "<html>No backend</html>");

        (await SyncAsync(SyncDataType.Boluses)).Success.Should().BeFalse();

        Stored<Bolus>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"title":"Forbidden","detail":"This operation requires the 'therapy.read' scope.","code":"missing_scope"}""")]
    [InlineData("""{"title":"Forbidden","detail":"This operation requires the \u0027therapy.read\u0027 scope."}""")]
    [InlineData("")]
    public async Task ATokenWithoutTheRightLeavesTheTypeOutOfAGoodSync(string body)
    {
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.Forbidden, body);

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeTrue();
        result.Errors.Should().BeEmpty();
        result.TypesNotPermitted.Should().Equal(SyncDataType.PatientInsulins);
        Stored<Bolus>().Should().ContainSingle();
        NotPermitted().Should().Equal(nameof(SyncDataType.PatientInsulins));
    }

    /// <summary>
    /// A page a proxy answers with can pass by the next sync. Read as a missing right, it would let the first dose add
    /// an insulin, after which the tenant copies none.
    /// </summary>
    [Fact]
    public async Task ARefusalThatDoesNotNameTheRightIsAFailure()
    {
        _remote.Answers[NocturneRemoteConstants.PatientInsulins] = (HttpStatusCode.Forbidden, "<html>Blocked</html>");

        var result = await SyncAsync(SyncDataType.Boluses);

        result.Success.Should().BeFalse();
        result.TypesNotPermitted.Should().BeEmpty();
        Stored<Bolus>().Should().BeEmpty();
    }

    [Fact]
    public async Task TheTypesNotPermittedAreKeptUntilARunReadsThemOrTheyAreSwitchedOff()
    {
        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.Forbidden, "");
        _remote.Answers[NocturneRemoteConstants.HeartRate] = (HttpStatusCode.Forbidden, "");
        await SyncAsync(SyncDataType.PatientDevices, SyncDataType.HeartRate);
        NotPermitted().Should().Equal("HeartRate", "PatientDevices");

        await SyncAsync(SyncDataType.Notes);
        NotPermitted().Should().Equal(["HeartRate", "PatientDevices"], "the run asked about neither");

        _remote.Answers[NocturneRemoteConstants.PatientDevices] = (HttpStatusCode.InternalServerError, "");
        await SyncAsync(SyncDataType.PatientDevices);
        NotPermitted().Should().Equal(["HeartRate", "PatientDevices"], "the remote did not say");

        _remote.Answers.Remove(NocturneRemoteConstants.PatientDevices);
        await SyncAsync(SyncDataType.PatientDevices);
        NotPermitted().Should().Equal("HeartRate");

        _config.SyncHeartRate = false;
        await SyncAsync(SyncDataType.Notes);
        NotPermitted().Should().BeEmpty();
    }

    private sealed class Remote : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        public Dictionary<string, (HttpStatusCode Status, string Body)> Answers { get; } = [];

        public Guid InsulinId { get; set; } = Insulin;

        public (Guid Insulin, Guid Device) Bolus { get; set; } = (Insulin, Pump);

        /// <summary>The device of the one reading the remote lists, or null for none.</summary>
        public Guid? GlucoseDevice { get; set; }

        public Action<string>? OnRequest { get; set; }

        public int Asked(string path) => Paths.IndexOf(path);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            // A remote from before the lists of every source answers for the list of one source a day.
            if (path.EndsWith("/all-sources", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            OnRequest?.Invoke(path);
            var (status, body) = Answers.TryGetValue(path, out var answer) ? answer : (HttpStatusCode.OK, path switch
            {
                NocturneRemoteConstants.PatientInsulins =>
                    $$"""[{"id":"{{InsulinId}}","name":"Humalog","insulinCategory":"RapidActing","isCurrent":true,"notes":"pump only"}]""",
                NocturneRemoteConstants.PatientDevices =>
                    $$"""[{"id":"{{Pump}}","deviceCategory":"InsulinPump","manufacturer":"Tandem","model":"Mobi","isCurrent":true}]""",
                NocturneRemoteConstants.HeartRate => "[]",
                NocturneRemoteConstants.TempBasals =>
                    $$"""
                    {"data":[{"id":"0199aaaa-0000-7000-8000-0000000000fe","startTimestamp":"2026-01-03T09:00:00Z",
                    "endTimestamp":"2026-01-03T09:30:00Z","rate":1.2,"patientDeviceId":"{{Pump}}",
                    "insulinContext":{"patientInsulinId":"{{Insulin}}","insulinName":"Humalog","dia":4,"peak":75} }],
                    "pagination":{"limit":500,"offset":0,"total":1} }
                    """,
                NocturneRemoteConstants.SensorGlucose when GlucoseDevice is { } device && request.RequestUri.Query.Contains("offset=") =>
                    $$"""
                    {"data":[{"id":"0199aaaa-0000-7000-8000-0000000000fd","timestamp":"2026-01-03T09:00:00Z","mgdl":120,
                    "patientDeviceId":"{{device}}"}],"pagination":{"limit":500,"offset":0,"total":1} }
                    """,
                NocturneRemoteConstants.Boluses => JsonSerializer.Serialize(new
                {
                    data = new[]
                    {
                        new
                        {
                            id = Guid.Parse("0199aaaa-0000-7000-8000-0000000000ff"), timestamp = "2026-01-03T09:00:00Z", insulin = 1.5,
                            patientDeviceId = Bolus.Device,
                            insulinContext = new { patientInsulinId = Bolus.Insulin, insulinName = "Humalog", dia = 4, peak = 75 },
                        },
                    },
                    pagination = new { limit = 500, offset = 0, total = 1 },
                }),
                _ => """{"data":[],"pagination":{"limit":500,"offset":0,"total":0}}""",
            });
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
