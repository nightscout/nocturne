using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Mappers;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>Upstream v15.0.9's treatment <c>dbAdd</c> dedup, read from the domain's stored treatments.</summary>
[Trait("Category", "Unit")]
public class TreatmentSocketCollectionTests
{
    private const string At = "2026-12-03T04:00:00.000Z";
    private const string StoredId = "5f0c00000000000000000001";
    private const string SentId = "5f0c00000000000000000002";
    private static readonly long T0 = DateTimeOffset.Parse(At).ToUnixTimeMilliseconds();

    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly List<Treatment> _created = [];
    private readonly TreatmentSocketCollection _collection;
    private List<Treatment> _window = [];
    private List<Treatment> _deleted = [];

    public TreatmentSocketCollectionTests()
    {
        _treatments
            .Setup(t => t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _window);
        _treatments
            .Setup(t => t.GetUploadsAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments
            .Setup(t => t.QueryTreatmentsAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _deleted);
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, CancellationToken _) =>
            {
                var batch = sent.ToList();
                _created.AddRange(batch);
                return new BulkWrite<Treatment>(batch, 0);
            });
        _treatments
            .Setup(t => t.UpdateTreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Treatment moved, CancellationToken _) =>
            {
                _saved = moved;
                return moved;
            });

        _treatments
            .Setup(t => t.GetCurrentTreatmentIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => id);
        _collection = new TreatmentSocketCollection(
            _treatments.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);
    }

    private Task<IReadOnlyList<LegacySocketStored>> Add(string json) =>
        _collection.AddAsync(JsonNode.Parse(json)!.AsObject(), CancellationToken.None);

    private static Treatment Stored(
        string id, long mills, string eventType, double? insulin = null, double? carbs = null,
        string? syncIdentifier = null, string? nsClientId = null) =>
        new()
        {
            Id = id,
            Mills = mills,
            EventType = eventType,
            Insulin = insulin,
            Carbs = carbs,
            SyncIdentifier = syncIdentifier,
            AdditionalProperties = nsClientId is null ? null : new() { [TreatmentClientId.NsClientIdField] = nsClientId },
        };

    [Fact]
    public async Task A_resend_with_the_same_NSCLIENT_ID_in_the_window_matches_the_stored_treatment()
    {
        _window = [Stored(StoredId, T0 + 1500, "Correction Bolus", insulin: 2, nsClientId: "n1")];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Correction Bolus","insulin":1,"NSCLIENT_ID":"n1"}""");

        answer.Should().ContainSingle().Which.Should().Match<LegacySocketStored>(
            stored => !stored.Written && stored.Document["_id"]!.GetValue<string>() == StoredId);
        _created.Should().BeEmpty();
    }

    /// <summary>
    /// Upstream finds an <c>NSCLIENT_ID</c> anywhere; the seam reads it only within the window, so a
    /// re-send whose time moved further than that is stored again.
    /// </summary>
    [Fact]
    public async Task An_NSCLIENT_ID_is_matched_only_within_the_window_around_the_new_treatments_time()
    {
        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note","NSCLIENT_ID":"n1"}""");

        _treatments.Verify(t => t.GetTreatmentsByRangeAsync(
            T0 - TreatmentSocketCollection.SimilarWindowMills, T0 + TreatmentSocketCollection.SimilarWindowMills,
            It.IsAny<CancellationToken>()), Times.Once);
        answer.Should().ContainSingle().Which.Written.Should().BeTrue();
        TreatmentClientId.NsClientIdOf(_created.Single()).Should().Be("n1");
    }

    [Fact]
    public async Task A_treatment_that_names_no_client_id_matches_one_at_its_time_and_event_type_that_names_none()
    {
        _window = [Stored("s", T0, "Note", insulin: 5)];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":1}""");

        answer.Should().ContainSingle().Which.Written.Should().BeFalse();
        _created.Should().BeEmpty();
    }

    /// <summary>An effective switch is served as a Note, and a Note beside it is another event.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1000, false)]
    [InlineData(0, true)]
    public async Task A_note_does_not_match_an_effective_profile_switch(long after, bool deleted)
    {
        var effective = Stored(StoredId, T0 + after, "Note");
        effective.OriginalProfileName = "Night";
        (deleted ? _deleted : _window).Add(effective);
        _treatments.Setup(t => t.IsTreatmentDeletedByUserAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note","notes":"x"}""");

        answer.Should().ContainSingle().Which.Written.Should().BeTrue();
        _saved.Should().BeNull();
    }

    [Fact]
    public async Task An_effective_profile_switch_matches_itself()
    {
        var effective = Stored(StoredId, T0, "Note");
        effective.OriginalProfileName = "Night";
        _window = [effective];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note","originalProfileName":"Night"}""");

        answer.Should().ContainSingle().Which.Written.Should().BeFalse();
        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_treatment_that_names_no_client_id_does_not_match_one_that_names_one()
    {
        _window = [Stored("s", T0, "Note", insulin: 5, syncIdentifier: "x")];

        await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":1}""");

        _created.Should().ContainSingle();
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData("b", true)]
    public async Task A_treatment_that_names_a_client_id_matches_only_one_with_the_same(string storedId, bool stores)
    {
        _window = [Stored("s", T0, "Note", insulin: 5, syncIdentifier: storedId)];

        await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":1,"syncIdentifier":"a"}""");

        _created.Should().HaveCount(stores ? 1 : 0);
    }

    [Theory]
    [InlineData("id", "c1", false)]
    [InlineData("id", "c2", true)]
    [InlineData("uuid", "c1", false)]
    [InlineData("uuid", "c2", true)]
    [InlineData("syncIdentifier", "c1", false)]
    [InlineData("syncIdentifier", "c2", true)]
    public async Task A_treatment_matches_the_stored_one_that_holds_each_client_id_it_names(
        string field, string sent, bool stores)
    {
        var stored = Stored("s", T0, "Note", insulin: 5);
        if (field == "syncIdentifier")
            stored.SyncIdentifier = "c1";
        else
            stored.AdditionalProperties = new() { [field] = "c1" };
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":9,"{{field}}":"{{sent}}"}""");

        _created.Should().HaveCount(stores ? 1 : 0);
    }

    [Fact]
    public async Task A_resend_with_the_uuid_a_stored_treatment_was_written_with_matches_it()
    {
        var written = new Treatment { AdditionalProperties = new() { [TreatmentClientId.UuidField] = "u1" } };
        var stored = Stored("s", T0, "Note", insulin: 5);
        stored.AdditionalProperties = TreatmentClientId.ToTreatment(TreatmentClientId.ToRecord(written));
        _window = [stored];

        var answered = await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":9,"uuid":"u1"}""");

        _created.Should().BeEmpty();
        answered.Should().ContainSingle();
    }

    [Theory]
    [InlineData("id")]
    [InlineData("uuid")]
    [InlineData("syncIdentifier")]
    public async Task A_treatment_that_names_a_client_id_does_not_match_one_that_names_none(string field)
    {
        _window = [Stored("s", T0, "Note", insulin: 5)];

        await Add($$"""{"created_at":"{{At}}","eventType":"Note","insulin":9,"{{field}}":"c1"}""");

        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_treatment_that_names_no_client_id_matches_the_stored_one_whatever_its_amounts()
    {
        _window = [Stored("s", T0, "Meal Bolus", carbs: 20, insulin: 2)];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":35,"insulin":4}""");

        answer.Should().ContainSingle().Which.Written.Should().BeFalse();
        _created.Should().BeEmpty();
        _treatments.Verify(t => t.UpdateTreatmentAsync(
            It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_similar_treatment_in_the_window_is_matched_and_takes_the_new_time()
    {
        var stored = Stored("s", T0 - 1000, "Meal Bolus", insulin: 2, carbs: 20);
        stored.Created_at = IsoTimestamp.FromUnixMilliseconds(T0 - 1000);
        _window = [stored];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","insulin":2,"carbs":20}""");

        answer.Should().ContainSingle().Which.Written.Should().BeFalse();
        _treatments.Verify(t => t.UpdateTreatmentAsync(
            "s", It.Is<Treatment>(moved => moved.Mills == T0 && moved.Created_at == At), It.IsAny<CancellationToken>()), Times.Once);
        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_similar_treatment_stored_with_credentials_takes_the_new_time_without_them()
    {
        var stored = Stored(StoredId, T0 - 1000, "Correction Bolus", insulin: 1.5);
        stored.AdditionalProperties = new() { ["secret"] = "s", ["token"] = "t", ["kept"] = 1 };
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Correction Bolus","insulin":1.5}""");

        _saved!.Mills.Should().Be(T0);
        _saved.AdditionalProperties.Should().ContainSingle().Which.Key.Should().Be("kept");
    }

    [Fact]
    public async Task Of_two_similar_treatments_the_oldest_is_matched()
    {
        _window =
        [
            Stored("5f0c0000000000000000000b", T0 + 1000, "Meal Bolus", carbs: 20),
            Stored("5f0c0000000000000000000a", T0 - 1000, "Meal Bolus", carbs: 20),
        ];

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":20}""");

        answer.Should().ContainSingle().Which.Document["_id"]!.GetValue<string>().Should().Be("5f0c0000000000000000000a");
    }

    [Fact]
    public async Task A_treatment_with_another_NSCLIENT_ID_is_not_similar_whatever_else_it_shares()
    {
        _window = [Stored("s", T0 - 1000, "Meal Bolus", carbs: 20, nsClientId: "n1")];

        await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":20,"NSCLIENT_ID":"n2"}""");

        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_duration_the_new_treatment_does_not_send_is_not_compared()
    {
        var stored = Stored("s", T0 - 1000, "Temp Basal", insulin: 1);
        stored.Absolute = 1;
        stored.Duration = 120;
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Temp Basal","insulin":1,"absolute":1}""");

        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_resent_fractional_duration_matches_the_stored_one_that_serves_it_exactly()
    {
        var stored = Stored("s", T0 - 1000, "Temporary Target");
        stored.Duration = 4.962561716636022;
        stored.DurationIsUploaded = true;
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Temporary Target","duration":4.962561716636022}""");

        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_resent_duration_that_differs_only_by_its_fraction_is_not_similar()
    {
        var stored = Stored("s", T0 - 1000, "Temporary Target");
        stored.Duration = 5;
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Temporary Target","duration":4.962561716636022}""");

        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_treatment_whose_amount_differs_is_not_similar()
    {
        _window = [Stored("s", T0 - 1000, "Meal Bolus", carbs: 20)];

        await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":30}""");

        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_treatment_the_user_deleted_blocks_its_resend()
    {
        _deleted = [Stored("s", T0, "Note", nsClientId: "n1")];
        _treatments.Setup(t => t.IsTreatmentDeletedByUserAsync("s", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note","NSCLIENT_ID":"n1"}""");

        answer.Should().BeEmpty();
        _created.Should().BeEmpty();
        _treatments.Verify(t => t.QueryTreatmentsAsync(
            It.Is<TreatmentQuery>(query => query.Find!.Contains("find[isValid]=false")), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_treatment_the_user_deleted_blocks_its_resend_with_another_amount()
    {
        _deleted = [Stored("s", T0, "Correction Bolus", insulin: 2, nsClientId: "n1")];
        _treatments.Setup(t => t.IsTreatmentDeletedByUserAsync("s", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Add($$"""{"created_at":"{{At}}","eventType":"Correction Bolus","insulin":1,"NSCLIENT_ID":"n1"}""");

        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_treatment_the_user_did_not_delete_does_not_block_a_resend()
    {
        _deleted = [Stored("s", T0, "Note", nsClientId: "n1")];

        await Add($$"""{"created_at":"{{At}}","eventType":"Note","NSCLIENT_ID":"n1"}""");

        _created.Should().ContainSingle();
    }

    [Fact]
    public async Task A_treatment_whose_id_is_already_stored_stores_nothing()
    {
        _treatments.Setup(t => t.GetWholeTreatmentToEditAsync("known", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored("known", T0 - 60_000, "Note"));

        var answer = await Add($$"""{"_id":"known","created_at":"{{At}}","eventType":"Note"}""");

        answer.Should().BeEmpty();
        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_treatment_with_an_id_is_stored_under_it()
    {
        var answer = await Add($$"""{"_id":"{{SentId}}","created_at":"{{At}}","eventType":"Note"}""");

        _created.Single().Id.Should().Be(SentId);
        answer.Single().Document["_id"]!.GetValue<string>().Should().Be(SentId);
    }

    /// <summary>The other send of the document is stored after this one looked for a match, or was stored and changed long ago.</summary>
    [Theory]
    [InlineData(0, null, false, false)]
    [InlineData(-600_000, null, false, true)]
    [InlineData(-600_000, "n1", false, false)]
    [InlineData(-600_000, null, true, true)]
    public async Task A_document_stored_under_the_id_of_its_content_is_answered_unless_it_is_another_event_by_now(
        long movedBy, string? nsClientId, bool deleted, bool storedAgain)
    {
        var dose = $$"""{"created_at":"{{At}}","eventType":"Correction Bolus","insulin":5{{(nsClientId is null ? "" : ",\"NSCLIENT_ID\":\"n1\"")}}}""";
        await Add(dose);
        var own = _created.Single().Id!;
        _created.Clear();
        if (deleted)
            _treatments.Setup(t => t.IsTreatmentDeletedByUserAsync(own, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        else
            _treatments.Setup(t => t.GetWholeTreatmentToEditAsync(own, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Stored(own, T0 + movedBy, "Correction Bolus", insulin: 5, nsClientId: nsClientId));

        var answer = (await Add(dose)).Should().ContainSingle().Which;

        answer.Written.Should().Be(storedAgain);
        if (storedAgain)
            _created.Should().ContainSingle().Which.Id.Should().NotBe(own).And.MatchRegex("^[0-9a-f]{24}$");
        else
            _created.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_sends_of_one_new_treatment_without_an_id_share_an_ObjectId_and_another_treatment_has_its_own()
    {
        var dose = $$"""{"created_at":"{{At}}","eventType":"Correction Bolus","insulin":5,"NSCLIENT_ID":"1"}""";

        (await Add(dose)).Should().ContainSingle().Which.Written.Should().BeTrue();
        await Add(dose);
        await Add(dose.Replace("\"1\"", "\"2\""));
        await Add(dose.Replace(",\"NSCLIENT_ID\":\"1\"", ""));

        var ids = _created.Select(t => t.Id).ToList();
        ids.Should().HaveCount(4).And.AllSatisfy(id => id.Should().MatchRegex("^[0-9a-f]{24}$"));
        ids[1].Should().Be(ids[0]);
        ids.Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task A_treatment_the_domain_refuses_stores_nothing()
    {
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentRefusedException("refused", new InvalidOperationException()));

        var answer = await Add($$"""{"created_at":"{{At}}","eventType":"Note"}""");

        answer.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_reads_the_stored_treatment_whole_and_answers_with_it_as_v1_serves_it()
    {
        var stored = Stored(StoredId, T0, "Note");
        stored.DataSource = "loop-connector";
        _treatments.Setup(t => t.GetWholeTreatmentToEditAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _window = [stored];

        var found = await _collection.FindAsync(StoredId, CancellationToken.None);
        var matched = await Add($$"""{"created_at":"{{At}}","eventType":"Note"}""");

        found!.Body["data_source"]!.GetValue<string>().Should().Be("loop-connector");
        matched.Single().Document.ContainsKey("data_source").Should().BeFalse();
    }

    [Fact]
    public async Task A_treatment_whose_batch_fails_stores_nothing()
    {
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentBatchFailedException([], 0, 1, false, new InvalidOperationException()));

        (await Add($$"""{"created_at":"{{At}}","eventType":"Note"}""")).Should().BeEmpty();
    }

    public static TheoryData<BulkWrite<Treatment>> WritesThatStoredNothing() =>
    [
        new BulkWrite<Treatment>([new Treatment { Id = StoredId }], 1),
        new BulkWrite<Treatment>([new Treatment { Id = StoredId }], 0)
        {
            Rejected = [new BulkWriteRejection<Treatment>(0, new Treatment(), "refused")],
        },
    ];

    [Theory]
    [MemberData(nameof(WritesThatStoredNothing))]
    public async Task A_create_that_skipped_or_rejected_the_treatment_answers_nothing(BulkWrite<Treatment> write)
    {
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(write);

        (await Add($$"""{"created_at":"{{At}}","eventType":"Note"}""")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_treatment_is_looked_for_within_the_window()
    {
        await Add($$"""{"created_at":"{{At}}","eventType":"Note"}""");

        _treatments.Verify(t => t.QueryTreatmentsAsync(
            It.Is<TreatmentQuery>(query =>
                query.Find!.Contains("find[created_at][$gte]=" + Uri.EscapeDataString("2026-12-03T03:59:58.000Z"))
                && query.Find.Contains("find[created_at][$lte]=" + Uri.EscapeDataString("2026-12-03T04:00:02.000Z"))),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_treatment_the_user_deleted_that_is_only_similar_blocks_its_resend()
    {
        _deleted = [Stored("s", T0 - 1000, "Meal Bolus", carbs: 20)];
        _treatments.Setup(t => t.IsTreatmentDeletedByUserAsync("s", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":20}""")).Should().BeEmpty();
        _created.Should().BeEmpty();
    }

    [Theory]
    [InlineData(2000, "Meal Bolus", false)]
    [InlineData(2001, "Meal Bolus", true)]
    [InlineData(1000, "Carb Correction", true)]
    public async Task A_similar_treatment_is_within_two_seconds_and_of_the_same_event_type(
        long apart, string eventType, bool stores)
    {
        _window = [Stored("s", T0 - apart, eventType, carbs: 20)];

        await Add($$"""{"created_at":"{{At}}","eventType":"Meal Bolus","carbs":20}""");

        _created.Should().HaveCount(stores ? 1 : 0);
    }

    [Theory]
    [InlineData("\"carbs\":0", false)]
    [InlineData("\"percent\":-50", true)]
    [InlineData("\"duration\":30", true)]
    [InlineData("\"insulin\":2", true)]
    [InlineData("\"insulin\":1", false)]
    [InlineData("\"absolute\":0.8", true)]
    [InlineData("\"absolute\":0.5", false)]
    public async Task A_similar_treatment_has_each_nonzero_amount_the_new_one_sends(string amount, bool stores)
    {
        var stored = Stored("s", T0 - 1000, "Temp Basal", carbs: 20);
        stored.Insulin = 1;
        stored.Absolute = 0.5;
        stored.Percent = -20;
        stored.Duration = 60;
        _window = [stored];

        await Add($$"""{"created_at":"{{At}}","eventType":"Temp Basal",{{amount}}}""");

        _created.Should().HaveCount(stores ? 1 : 0);
    }

    private Treatment? _saved;

    private async Task<bool> Change(Treatment stored, string set = "{}", params string[] unset)
    {
        _treatments
            .Setup(t => t.GetWholeTreatmentToEditAsync(stored.Id!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

        return await _collection.ChangeAsync(
            stored.Id!, JsonNode.Parse(set)!.AsObject(), unset, CancellationToken.None);
    }

    private static Treatment PreBolusCarbHalf() => new()
    {
        Id = StoredId,
        LegacyId = "legacy-carb",
        RecordId = Guid.Parse("0197f3a0-0000-7000-8000-000000000001"),
        PreBolusMealId = "meal-1",
        Mills = T0,
        EventType = "Carb Correction",
        Carbs = 20,
        Notes = "before",
    };

    private static Treatment DerivedDurationTempBasal() => new()
    {
        Id = StoredId,
        LegacyId = "legacy-temp",
        RecordId = Guid.Parse("0197f3a0-0000-7000-8000-000000000002"),
        DeliveredRate = 1.5,
        Mills = T0,
        EventType = "Temp Basal",
        Insulin = 1,
        Rate = 2,
        Notes = "before",
    };

    public static TheoryData<string> StoredRecords() => new() { nameof(PreBolusCarbHalf), nameof(DerivedDurationTempBasal) };

    private static Treatment StoredNamed(string factory) =>
        factory == nameof(PreBolusCarbHalf) ? PreBolusCarbHalf() : DerivedDurationTempBasal();

    [Theory]
    [MemberData(nameof(StoredRecords))]
    public async Task A_dbUpdate_changes_only_the_fields_it_names(string factory)
    {
        var stored = StoredNamed(factory);
        var before = stored.ShallowCopy();

        (await Change(stored, """{"notes":"after"}""")).Should().BeTrue();

        _saved.Should().BeEquivalentTo(before, options => options.Excluding(t => t.Notes).Excluding(t => t.IsSentAsChange));
        _saved!.Notes.Should().Be("after");
        _saved.IsSentAsChange.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(StoredRecords))]
    public async Task A_dbUpdateUnset_changes_only_the_fields_it_names(string factory)
    {
        var stored = StoredNamed(factory);
        var before = stored.ShallowCopy();

        (await Change(stored, "{}", "notes")).Should().BeTrue();

        _saved.Should().BeEquivalentTo(before, options => options.Excluding(t => t.Notes).Excluding(t => t.IsSentAsChange));
        _saved!.Notes.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"rate":"0,8","duration":30}""", null, true, 30d, false)]
    [InlineData("""{"absolute":0.8,"duration":"30 min"}""", 0.8, false, 0d, true)]
    [InlineData("""{"rate":0,"duration":30}""", 0d, false, 30d, false)]
    public async Task A_dbAdd_of_a_temp_basal_hands_over_what_cannot_be_read_as_unread(
        string fields, double? rate, bool rateIsUnread, double minutes, bool durationIsUnread)
    {
        var document = JsonNode.Parse(fields)!.AsObject();
        document["created_at"] = At;
        document["eventType"] = "Temp Basal";

        await _collection.AddAsync(document, CancellationToken.None);

        var created = _created.Single();
        (created.Rate, created.RateIsUnread, created.Duration, created.DurationIsUnread).Should()
            .Be((rate, rateIsUnread, (double?)minutes, durationIsUnread));
    }

    [Theory]
    [InlineData("""{"rate":"1,2"}""", 0.8, 30d)]
    [InlineData("""{"rate":"1,2","duration":45}""", 0.8, 45d)]
    [InlineData("""{"duration":"45 min"}""", 0.8, 30d)]
    [InlineData("""{"absolute":1.2,"duration":"45 min"}""", 1.2, 30d)]
    public async Task A_dbUpdate_of_a_temp_basal_keeps_what_is_stored_of_a_value_that_cannot_be_read(
        string set, double absolute, double minutes)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(T0).UtcDateTime;
        var stored = TempBasalToTreatmentMapper.ToTreatment(new V4Models.TempBasal
        {
            LegacyId = StoredId,
            StartTimestamp = start,
            EndTimestamp = start.AddMinutes(30),
            Rate = 0.8,
            Origin = V4Models.TempBasalOrigin.Manual,
        });

        (await Change(stored, set)).Should().BeTrue();

        (_saved!.Absolute, _saved.Duration).Should().Be((absolute, minutes));
    }

    [Fact]
    public async Task An_unrelated_dbUpdate_neither_resanitizes_a_stored_text_nor_fills_a_missing_offset()
    {
        var stored = PreBolusCarbHalf();
        stored.EnteredBy = "a & b";
        stored.UtcOffset = null;

        await Change(stored, """{"carbs":25}""");

        (_saved!.EnteredBy, _saved.UtcOffset, _saved.Carbs).Should().Be(("a & b", (int?)null, 25.0));
    }

    [Fact]
    public async Task A_dbUpdate_sanitizes_the_text_it_names()
    {
        var stored = PreBolusCarbHalf();
        stored.EnteredBy = "a & b";

        await Change(stored, """{"notes":"<script>alert(1)</script>walk"}""");

        _saved!.Notes.Should().Be("walk");
        _saved.EnteredBy.Should().Be("a & b");
    }

    private async Task<string> Through(LegacySocketEvent socketEvent, Treatment stored, string data)
    {
        _treatments
            .Setup(t => t.GetWholeTreatmentToEditAsync(stored.Id!, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var service = new LegacySocketWriteService(
            [_collection], new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            socketEvent,
            JsonDocument.Parse($$"""{"collection":"treatments","_id":"{{stored.Id}}","data":{{data}}}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true),
            CancellationToken.None);
        return answer.ToJsonString();
    }

    [Fact]
    public async Task A_dbUpdate_to_isValid_false_takes_back_the_upload_and_a_dbRemove_deletes_the_treatment()
    {
        var answer = await Through(LegacySocketEvent.DbUpdate, Stored(StoredId, T0, "Note"), """{"isValid":false}""");

        answer.Should().Be("""{"result":"success"}""");
        _treatments.Verify(t => t.TakeBackTreatmentAsync(StoredId, It.IsAny<CancellationToken>()), Times.Once);
        _treatments.Verify(t => t.DeleteTreatmentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await _collection.RemoveAsync(StoredId, CancellationToken.None);

        _treatments.Verify(t => t.TakeBackTreatmentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _treatments.Verify(t => t.DeleteTreatmentAsync(StoredId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_dbUpdate_reads_the_stored_treatment_once_and_writes_over_the_one_it_read()
    {
        var read = PreBolusCarbHalf();
        var changedSince = PreBolusCarbHalf();
        changedSince.Notes = "changed since";
        _treatments
            .SetupSequence(t => t.GetWholeTreatmentToEditAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(read)
            .ReturnsAsync(changedSince);
        var service = new LegacySocketWriteService(
            [_collection], new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            LegacySocketEvent.DbUpdate,
            JsonDocument.Parse($$$"""{"collection":"treatments","_id":"{{{StoredId}}}","data":{"carbs":25}}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true),
            CancellationToken.None);

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        (_saved!.Notes, _saved.Carbs).Should().Be(("before", 25.0));
        _treatments.Verify(t => t.GetWholeTreatmentToEditAsync(StoredId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_dbUpdate_sanitizes_the_text_it_names_whatever_the_case_of_its_key()
    {
        var stored = PreBolusCarbHalf();

        (await Through(LegacySocketEvent.DbUpdate, stored, """{"NOTES":"<script>alert(1)</script>walk"}"""))
            .Should().Be("""{"result":"success"}""");

        stored.Notes.Should().Be("walk");
    }

    [Theory]
    [InlineData("SRVCREATED")]
    [InlineData("SRVMODIFIED")]
    public async Task A_dbUpdateUnset_of_a_server_field_in_another_case_leaves_it(string key)
    {
        var stored = PreBolusCarbHalf();
        stored.SrvCreated = T0 - 60_000;
        stored.SrvModified = T0 - 30_000;

        (await Through(LegacySocketEvent.DbUpdateUnset, stored, $$"""{"{{key}}":1}"""))
            .Should().Be("""{"result":"success"}""");

        (stored.SrvCreated, stored.SrvModified).Should().Be((T0 - 60_000, T0 - 30_000));
    }

    [Theory]
    [InlineData("NOTES", "notes")]
    [InlineData("Created_At", "created_at")]
    [InlineData("custom", "custom")]
    public void A_key_is_resolved_to_the_wire_name_the_treatment_reads_it_as(string key, string wire) =>
        _collection.WireName(key).Should().Be(wire);

    [Fact]
    public async Task A_dbUpdate_that_names_a_time_with_an_offset_settles_the_offset()
    {
        var stored = PreBolusCarbHalf();

        await Change(stored, """{"created_at":"2026-12-03T14:00:00.000+10:00"}""");

        (_saved!.UtcOffset, _saved.Mills).Should().Be((600, DateTimeOffset.Parse("2026-12-03T04:00:00Z").ToUnixTimeMilliseconds()));
    }

    [Fact]
    public async Task A_dbUpdate_reads_its_values_as_the_v1_endpoints_do()
    {
        var stored = PreBolusCarbHalf();

        await Change(stored, """{"carbs":"20","INSULIN":3}""");

        (_saved!.Carbs, _saved.Insulin).Should().Be((20.0, 3.0));
    }

    [Fact]
    public async Task A_dbUpdate_that_names_the_time_moves_the_record()
    {
        var stored = PreBolusCarbHalf();

        await Change(stored, """{"created_at":"2026-12-03T05:00:00.000Z"}""");

        _saved!.Mills.Should().Be(T0 + 3_600_000);
        _saved.PreBolusMealId.Should().Be("meal-1");
    }

    [Fact]
    public async Task A_dbUpdate_of_mills_alone_does_not_move_the_record()
    {
        await Change(PreBolusCarbHalf(), $$"""{"mills":{{T0 + 3_600_000}}}""");

        (_saved!.Mills, _saved.Created_at).Should().Be((T0, At));
    }

    [Fact]
    public async Task A_dbUpdate_of_created_at_and_mills_reads_at_created_at()
    {
        await Change(PreBolusCarbHalf(), $$"""{"created_at":"2026-12-03T05:00:00.000Z","mills":{{T0 + 7_200_000}}}""");

        (_saved!.Mills, _saved.Created_at).Should().Be((T0 + 3_600_000, "2026-12-03T05:00:00.000Z"));
    }

    [Theory]
    [InlineData("""{"utcOffset":120}""", 600, 120)]
    [InlineData("""{"eventTime":"2026-12-03T05:00:00.000Z"}""", 600, 600)]
    [InlineData("""{"eventTime":"2026-12-03T05:00:00.000Z"}""", null, null)]
    [InlineData("""{"date":1795924800000}""", null, null)]
    public async Task A_dbUpdate_of_another_time_field_keeps_the_offset_it_sends_or_the_stored_one(
        string set, int? stored, int? offset)
    {
        var record = PreBolusCarbHalf();
        record.UtcOffset = stored;

        await Change(record, set);

        (_saved!.UtcOffset, _saved.Mills).Should().Be((offset, T0));
    }

    [Fact]
    public async Task A_dbUpdate_of_insulin_or_rate_alone_leaves_a_derived_duration_following_them()
    {
        var stored = DerivedDurationTempBasal();
        await Change(stored, """{"insulin":2}""");
        (_saved!.HasSetDuration, _saved.Duration).Should().Be((false, 60.0));

        stored = DerivedDurationTempBasal();
        await Change(stored, """{"rate":4}""");
        (_saved!.HasSetDuration, _saved.Duration).Should().Be((false, 15.0));
    }

    [Fact]
    public async Task A_dbUpdate_that_names_duration_sets_one_and_an_unset_of_it_derives_it_again()
    {
        var stored = DerivedDurationTempBasal();
        await Change(stored, """{"duration":45}""");
        (_saved!.HasSetDuration, _saved.Duration).Should().Be((true, 45.0));

        await Change(_saved, "{}", "duration");
        (_saved!.HasSetDuration, _saved.Duration).Should().Be((false, 30.0));
    }

    [Fact]
    public async Task An_unset_removes_a_field_the_record_keeps_in_its_additional_properties()
    {
        var stored = PreBolusCarbHalf();
        stored.AdditionalProperties = new() { ["custom"] = "x", ["kept"] = "y" };

        await Change(stored, """{"other":1}""", "custom");

        _saved!.AdditionalProperties!.Keys.Should().BeEquivalentTo("kept", "other");
    }

    [Fact]
    public async Task An_update_saves_the_record_under_the_id_it_names()
    {
        var replaced = await Change(Stored(StoredId, T0, "Note"), $$"""{"_id":"{{SentId}}","created_at":"{{At}}"}""");

        replaced.Should().BeTrue();
        _treatments.Verify(t => t.UpdateTreatmentAsync(
            StoredId, It.Is<Treatment>(record => record.Id == StoredId), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task An_update_the_domain_refuses_is_reported()
    {
        _treatments
            .Setup(t => t.UpdateTreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TreatmentRefusedException("refused", new InvalidOperationException()));

        var replaced = await Change(Stored("s", T0, "Note"), $$"""{"created_at":"{{At}}"}""");

        replaced.Should().BeFalse();
    }
}
