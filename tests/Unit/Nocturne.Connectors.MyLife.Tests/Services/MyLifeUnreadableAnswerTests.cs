using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>What a sync stores and reports when mylife answers with something that cannot be read, or with nothing.</summary>
[Trait("Category", "Unit")]
public class MyLifeUnreadableAnswerTests
{
    private const string September = "202609";
    private const string October = "202610";
    private const string November = "202611";
    private const string Events = "SyncEventsResult";
    private const string Settings = "SyncPumpSettingsResult";
    private const string UnknownCharset = "a page with an unknown charset";
    private const string Secret = "content-of-the-answer";

    private static readonly DateTime InSeptember = Utc(9, 28, 22);
    private static readonly DateTime InOctober = Utc(10, 30, 8);
    private static readonly DateTime InNovember = Utc(11, 2, 8);
    private static readonly DateTime StartOfNovember = Utc(11, 1, 0);

    private readonly StoringConnectorPublisher _store = new() { Watermark = InSeptember.AddHours(-1) };
    private readonly SoapStubHandler _mylife = new(loginSucceeds: true);
    private readonly ListLogger<MyLifeConnectorService> _logger = new();
    private readonly MyLifeConnectorService _service;

    public MyLifeUnreadableAnswerTests()
    {
        (_service, _, _) = MyLifeSyncHarness.BuildService(
            new HttpClient(_mylife), Guid.NewGuid(), publisher: _store,
            clock: new FakeTimeProvider(new DateTimeOffset(Utc(11, 3, 9))), logger: _logger);
        _mylife.Answers[September] = Answer(Events, Bolus(InSeptember));
        _mylife.Answers[October] = Answer(Events, Bolus(InOctober));
        _mylife.Answers[November] = Answer(Events, Bolus(InNovember));
        _mylife.Answers[SoapStubHandler.PumpSettings] = Answer(Settings, Readout());
    }

    public static TheoryData<string> UnreadableAnswers() =>
    [
        "not XML",
        "an HTML page",
        "a page with a broken tag",
        UnknownCharset,
        "an XHTML page",
        "an XHTML page with a document type",
        "a SOAP fault",
        "a SOAP fault beside a result",
        "not Base64",
        "not encrypted",
        "not a ZIP file",
        "an empty file",
        "a ZIP file that is cut off",
        "a ZIP file with damaged data",
        "a ZIP file that says it is encrypted",
        "JSON that does not parse",
        "JSON of another shape",
    ];

    public static TheoryData<string> EmptyAnswers() =>
        ["an empty body", "a missing result", "an empty result", "a ZIP file with no files", "a ZIP file with no events"];

    [Theory]
    [MemberData(nameof(UnreadableAnswers))]
    public async Task A_month_that_cannot_be_read_stops_the_run_until_a_later_sync_reads_it(string answer)
    {
        Give(October, answer, Events);

        var result = await ScheduledAsync();

        ShouldReportAnUnreadableAnswer(result, $"month {October}");
        StoredBoluses().Should().Equal(InSeptember);
        _mylife.AskedMonths.Should().Equal(September, October);

        _mylife.AskedMonths.Clear();
        _mylife.Charsets.Clear();
        _mylife.Answers[October] = Answer(Events, Bolus(InOctober));

        (await ScheduledAsync()).Success.Should().BeTrue();
        _mylife.AskedMonths.Should().Equal(September, October, November);
        StoredBoluses().Should().Equal(InSeptember, InOctober, InNovember);
    }

    [Fact]
    public async Task A_refused_request_keeps_its_own_reason_whatever_the_charset_of_its_page()
    {
        var mylife = new SoapStubHandler(loginSucceeds: true, HttpStatusCode.ServiceUnavailable);
        mylife.Charsets[September] = "windows-1252";
        var (service, _, _) = MyLifeSyncHarness.BuildService(
            new HttpClient(mylife), Guid.NewGuid(), publisher: _store,
            clock: new FakeTimeProvider(new DateTimeOffset(Utc(11, 3, 9))));

        var result = await service.SyncDataAsync(Config(), CancellationToken.None);

        mylife.AskedMonths.Should().Equal(September);
        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
    }

    [Fact]
    public async Task An_address_that_cannot_be_used_is_not_an_unreadable_answer()
    {
        var soap = new MyLifeSoapClient(new HttpClient(_mylife), NullLogger<MyLifeSoapClient>.Instance);

        var sync = () => soap.SyncEventsAsync("http://svc.example", "patient-1", "token", October, CancellationToken.None);

        await sync.Should().ThrowAsync<UnusableConnectorAddressException>();
    }

    [Theory]
    [MemberData(nameof(EmptyAnswers))]
    public async Task A_month_with_no_events_does_not_stop_the_run(string answer)
    {
        Give(October, answer, Events);

        var result = await ScheduledAsync();

        result.Success.Should().BeTrue();
        StoredBoluses().Should().Equal(InSeptember, InNovember);
    }

    [Theory]
    [MemberData(nameof(UnreadableAnswers))]
    public async Task Pump_settings_that_cannot_be_read_fail_the_run_after_the_events_are_stored(string answer)
    {
        Give(SoapStubHandler.PumpSettings, answer, Settings);

        var result = await ScheduledAsync();

        ShouldReportAnUnreadableAnswer(result, "the pump settings");
        StoredBoluses().Should().Equal(InSeptember, InOctober, InNovember);
        _store.Offered.Keys.Should().NotContain([nameof(Profile), nameof(ProfileActivation)]);
    }

    [Theory]
    [MemberData(nameof(EmptyAnswers))]
    public async Task Pump_settings_with_no_programs_do_not_fail_the_run(string answer)
    {
        (await ScheduledAsync()).Success.Should().BeTrue();
        _store.Offered.Keys.Should().Contain([nameof(Profile), nameof(ProfileActivation)]);
        var offered = _store.Offered[nameof(Profile)];
        Give(SoapStubHandler.PumpSettings, answer, Settings);

        (await ScheduledAsync()).Success.Should().BeTrue();

        _store.Offered[nameof(Profile)].Should().Be(offered);
    }

    [Fact]
    public async Task A_month_that_ends_where_the_range_of_a_person_starts_is_passed_over()
    {
        _store.Watermark = InNovember;
        _mylife.Answers[October] = Body("not a ZIP file", Events);

        var result = await RangeAsync(StartOfNovember);

        _mylife.AskedMonths.Should().Equal(October, November);
        ShouldReportAnUnreadableAnswer(result, $"month {October}");
        StoredBoluses().Should().Equal(InNovember);
        _store.Offered.Keys.Should().Contain(nameof(Profile));
    }

    [Fact]
    public async Task A_month_that_the_range_of_a_person_starts_in_is_not_passed_over()
    {
        _store.Watermark = InNovember;
        _mylife.Answers[October] = Body("not a ZIP file", Events);

        var result = await RangeAsync(StartOfNovember.AddMilliseconds(-1));

        ShouldReportAnUnreadableAnswer(result, $"month {October}");
        StoredBoluses().Should().BeEmpty();
    }

    /// <summary>A sync reads from the resume point, which can be before the start a person gave.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_month_between_the_resume_point_and_the_start_of_a_person_is_passed_over(bool range)
    {
        _mylife.Answers[October] = Body("not a ZIP file", Events);

        var result = range
            ? await RangeAsync(StartOfNovember)
            : await RunAsync(new SyncRequest { From = StartOfNovember });

        ShouldReportAnUnreadableAnswer(result, $"month {October}");
        StoredBoluses().Should().Equal(InSeptember, InNovember);
    }

    /// <summary>
    /// Whose carbs a bolus and an entry store depends on what is within two minutes, and that can be in the month that
    /// cannot be read.
    /// </summary>
    [Fact]
    public async Task Carbs_beside_a_month_that_is_passed_over_are_not_decided()
    {
        _mylife.Answers[September] = Answer(Events, Carbs(Utc(10, 1, 0).AddMinutes(-1), 10), Carbs(InSeptember, 20));
        _mylife.Answers[October] = Body("not a ZIP file", Events);
        _mylife.Answers[November] = Answer(Events, Carbs(StartOfNovember.AddMinutes(1), 30), Carbs(InNovember, 40));

        await RunAsync(new SyncRequest { From = StartOfNovember });

        _store.Stored.Values.OfType<CarbIntake>().Select(carbs => carbs.Carbs).Should().BeEquivalentTo([20.0, 40.0]);
    }

    private void ShouldReportAnUnreadableAnswer(SyncResult result, string what)
    {
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AnswerUnreadable);
        result.Errors.Should().ContainSingle().Which.Should().Contain(what).And.NotContain(Secret);
        _logger.Described.Should().NotContain(entry => entry.Contains(Secret)).And.Contain(entry => entry.Contains(what));
    }

    private IEnumerable<DateTime> StoredBoluses() =>
        _store.Stored.Values.OfType<Bolus>().Select(bolus => bolus.Timestamp).Order();

    /// <summary>Runs the scheduled sync, and moves the resume point to the newest bolus stored, as the store does.</summary>
    private async Task<SyncResult> ScheduledAsync()
    {
        var result = await _service.SyncDataAsync(Config(), CancellationToken.None);
        _store.Watermark = StoredBoluses().Append(_store.Watermark!.Value).Max();
        return result;
    }

    private Task<SyncResult> RangeAsync(DateTime from) => RunAsync(new SyncRequest { From = from, To = Utc(11, 3, 9) });

    private Task<SyncResult> RunAsync(SyncRequest request) => _service.SyncDataAsync(request, Config(), CancellationToken.None);

    private static MyLifeConnectorConfiguration Config() => new()
    {
        Username = "user@example.com",
        Password = "secret",
        PatientId = "patient-1",
    };

    private void Give(string key, string answer, string element)
    {
        _mylife.Answers[key] = Body(answer, element);
        if (answer == UnknownCharset)
            _mylife.Charsets[key] = "windows-1252";
    }

    private static string Body(string answer, string element)
    {
        var zip = MyLifeArchives.Zip($$"""[{"Id":"{{Secret}}"}]""");
        return answer switch
        {
            "not XML" => Secret,
            "an HTML page" => $"<!DOCTYPE html><html><body><p>{Secret}<br></body></html>",
            "a page with a broken tag" => $"<html><{Secret}></html>",
            "an XHTML page" or UnknownCharset => $"<html xmlns=\"http://www.w3.org/1999/xhtml\"><body>{Secret}</body></html>",
            "an XHTML page with a document type" =>
                "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"http://localhost:9/xhtml1-strict.dtd\">"
                + $"<html xmlns=\"http://www.w3.org/1999/xhtml\"><body>{Secret}</body></html>",
            "a SOAP fault" => SoapStubHandler.Envelope("Fault", $"<faultstring>{Secret}</faultstring>"),
            "a SOAP fault beside a result" => Answer(element).Replace(
                $"<{element}>", $"<Fault>{Secret}</Fault><{element}>", StringComparison.Ordinal),
            "not Base64" => SoapStubHandler.Envelope(element, Secret + "!"),
            "not encrypted" => SoapStubHandler.Envelope(element, Convert.ToBase64String(zip)),
            "not a ZIP file" => Encrypted(element, Encoding.UTF8.GetBytes(Secret)),
            "an empty file" => Encrypted(element, []),
            "a ZIP file that is cut off" => Encrypted(element, zip[..^30]),
            "a ZIP file with damaged data" => Encrypted(element, Damaged(zip)),
            "a ZIP file that says it is encrypted" => Encrypted(element, MarkedEncrypted(zip)),
            "JSON that does not parse" => File(element, $"[{{\"Id\":\"{Secret}\""),
            "JSON of another shape" => File(element, $"{{\"Id\":\"{Secret}\"}}"),
            "an empty body" => " ",
            "a missing result" => SoapStubHandler.Envelope("SomethingElse", ""),
            "an empty result" => SoapStubHandler.Envelope(element, ""),
            "a ZIP file with no files" => Encrypted(element, MyLifeArchives.Zip()),
            "a ZIP file with no events" => Answer(element),
            _ => throw new ArgumentOutOfRangeException(nameof(answer), answer, null),
        };
    }

    /// <summary>The file with the first bytes of its compressed data, after a local header of 36 bytes, overwritten.</summary>
    private static byte[] Damaged(byte[] zip)
    {
        zip.AsSpan(36, 8).Fill(0xFF);
        return zip;
    }

    /// <summary>The file with the flags of strong encryption set on its one entry in the central directory.</summary>
    private static byte[] MarkedEncrypted(byte[] zip)
    {
        zip[zip.AsSpan().IndexOf("PK\u0001\u0002"u8) + 8] |= 0x41;
        return zip;
    }

    private static string Encrypted(string element, byte[] data) =>
        SoapStubHandler.Envelope(element, MyLifeArchives.Encrypted(data));

    private static string Answer(string element, params string[] items) => File(element, $"[{string.Join(',', items)}]");

    private static string File(string element, string json) => Encrypted(element, MyLifeArchives.Zip(json));

    private static string Bolus(DateTime at) => Event(MyLifeEventType.BolusNormal, at, "5", "{\"AmountOfBolus\":5}");

    private static string Carbs(DateTime at, int grams) => Event(MyLifeEventType.CarbCorrection, at, $"{grams}", null);

    private static string Event(MyLifeEventType type, DateTime at, string value, string? info) => JsonSerializer.Serialize(new
    {
        EventTypeId = (int)type,
        EventDateTime = MyLifeArchives.Ticks(at),
        Value = value,
        InformationFromDevice = info,
        PatientId = "patient-1",
        DeviceId = "device-1",
    });

    private static string Readout() => JsonSerializer.Serialize(new
    {
        Id = "readout-1",
        DeviceSerialNumber = "SN-1",
        ActiveBasalProgramName = "Day",
        UploadDateTime = MyLifeArchives.Ticks(InSeptember),
        BasalPrograms = new[]
        {
            new
            {
                BasalProgramName = "Day",
                BasalProgramEntries = new[] { new { Hour = 0, Minute = 0, BasalRateUnitsPerHour = "0.8" } },
            },
        },
    });

    private static DateTime Utc(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);
}
