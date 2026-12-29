using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;
using V1Treatments = Nocturne.API.Controllers.V1.TreatmentsController;
using V3Treatments = Nocturne.API.Controllers.V3.TreatmentsController;

namespace Nocturne.API.Tests.Authorization;

/// <summary><see cref="ProfileSwitchWriteScopeGuard"/> on every route that writes a legacy treatment.</summary>
[Trait("Category", "Unit")]
public class ProfileSwitchWriteScopeTests
{
    private const string SwitchId = "507f1f77bcf86cd799439011";
    private const string NoteId = "507f1f77bcf86cd799439012";

    private const string Switch =
        """{"eventType":"Profile Switch","profile":"Night","duration":0,"created_at":"2026-12-01T10:00:00.000Z","date":1796119200000,"app":"test"}""";

    private const string Note =
        """{"eventType":"Note","notes":"x","created_at":"2026-12-01T10:00:00.000Z","date":1796119200000,"app":"test"}""";

    /// <summary>Stored as a switch, since the markup is taken out before it is stored.</summary>
    private static readonly string Markup = Switch.Replace("Profile Switch", "<x>Profile Switch");

    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly DefaultHttpContext _http = new();
    private readonly List<Treatment> _stored = [];
    private int _writes;

    public ProfileSwitchWriteScopeTests()
    {
        _treatments
            .Setup(t => t.ReachesAProfileSwitchAsync(
                It.IsAny<IReadOnlyCollection<Treatment>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Treatment> written, IReadOnlyCollection<string> ids, bool _, CancellationToken _) =>
                ids.Concat(written.SelectMany(t => new[] { t.Id, t.SyncIdentifier })).Contains(SwitchId));
        _treatments
            .Setup(t => t.GetTreatmentToEditAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => new Treatment
            {
                Id = id,
                EventType = id == SwitchId ? "Profile Switch" : "Note",
                Mills = 1796119200000,
            });
        _treatments
            .Setup(t => t.GetUploadsAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments
            .Setup(t => t.FindSameEventIdsAsync(It.IsAny<IReadOnlyCollection<Treatment>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Treatment, string>());
        _treatments
            .Setup(t => t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _treatments
            .Setup(t => t.CreateV1TreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, bool _, CancellationToken _) => Stored(sent));
        _treatments
            .Setup(t => t.CreateTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync((IEnumerable<Treatment> sent, WriteOrigin _, CancellationToken _) => Stored(sent));
        _treatments
            .Setup(t => t.UpdateV1TreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync((string _, Treatment sent, CancellationToken _) => sent);
        _treatments
            .Setup(t => t.UpdateTreatmentAsync(It.IsAny<string>(), It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync((string _, Treatment sent, CancellationToken _) => sent);
        _treatments
            .Setup(t => t.Patched(It.IsAny<Treatment>(), It.IsAny<JsonElement>()))
            .Returns((Treatment stored, JsonElement patch) => new Treatment
            {
                Id = stored.Id,
                EventType = patch.TryGetProperty("eventType", out var type) ? type.GetString() : stored.EventType,
                OriginalProfileName = patch.TryGetProperty("originalProfileName", out var name) ? name.GetString() : null,
            });
        _treatments
            .Setup(t => t.PatchTreatmentAsync(It.IsAny<string>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync((string id, JsonElement _, CancellationToken _) => new Treatment { Id = id });
        _treatments
            .Setup(t => t.DeleteTreatmentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _writes++)
            .ReturnsAsync(true);
    }

    private BulkWrite<Treatment> Stored(IEnumerable<Treatment> sent)
    {
        List<Treatment> written = [.. sent];
        _stored.AddRange(written);
        return new BulkWrite<Treatment>(written, 0);
    }

    /// <summary>The writes that store, change or delete a switch, by the route each takes.</summary>
    private static readonly string[] SwitchWriteNames =
    [
        "v1 post", "v1 post batch", "v1 put", "v1 put id", "v1 put over a switch", "v1 post over a switch",
        "v1 delete", "v3 post", "v3 bulk", "v3 put", "v3 put over a switch", "v3 patch into a switch",
        "v3 patch a switch", "v3 delete", "v3 post markup", "v3 bulk markup", "v3 put markup", "v3 patch into an effective switch",
        "v1 post over a sync id", "v3 post over a sync id", "v3 bulk over a sync id",
    ];

    public static TheoryData<string> SwitchWrites => new(SwitchWriteNames);

    [Theory]
    [MemberData(nameof(SwitchWrites))]
    public async Task ASwitch_NeedsTheTherapyScopeOfAMemberAndOfAnApp(string write)
    {
        foreach (var caller in new[]
                 {
                     new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie },
                     new AuthContext { IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, ClientId = "an-app" },
                 })
        {
            Present(caller, Scope.TreatmentsReadWrite, Scope.TherapyRead);

            (await WriteAsync(write)).Should().BeOfType<ScopeForbiddenResult>($"{caller.AuthType} may not switch the profile");
            _writes.Should().Be(0);
        }
    }

    [Theory]
    [MemberData(nameof(SwitchWrites))]
    public async Task ASwitch_IsWrittenWithTheTherapyScope(string write)
    {
        Present(
            new AuthContext { IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, ClientId = "an-app" },
            Scope.TreatmentsReadWrite, Scope.TherapyReadWrite);

        (await WriteAsync(write)).Should().NotBeOfType<ScopeForbiddenResult>();
    }

    [Theory]
    [InlineData(AuthType.DirectGrant, Scope.FullAccess, true)]
    [InlineData(AuthType.ApiKey, Scope.FullAccess, true)]
    [InlineData(AuthType.OAuthAccessToken, Scope.TherapyReadWrite, true)]
    [InlineData(AuthType.DirectGrant, Scope.TherapyRead, false)]
    [InlineData(AuthType.ApiKey, Scope.TherapyRead, false)]
    [InlineData(AuthType.OAuthAccessToken, Scope.TherapyRead, false)]
    public async Task ASwitch_OfAnOwnTokenWithTheTreatmentsScope_IsWrittenWhenItsHolderMayWriteOne(
        AuthType type, string holds, bool written)
    {
        var (holder, tenant) = (Guid.NewGuid(), Guid.NewGuid());
        _http.SetTenantContext(new TenantContext(tenant, "default", "Default", IsActive: true, IsDemo: false));
        new RequestMembership(holder, tenant, new MembershipFacts(
            Guid.NewGuid(), new TenantMemberAccess(new HashSet<string> { Scope.TreatmentsReadWrite, holds }, false, null), null, null)).StoreOn(_http);
        Present(new AuthContext { IsAuthenticated = true, AuthType = type, SubjectId = holder }, Scope.TreatmentsReadWrite);

        foreach (var write in SwitchWriteNames)
            ((await WriteAsync(write)) is not ScopeForbiddenResult).Should().Be(written, write);
    }

    [Theory]
    [InlineData("v1 post note")]
    [InlineData("v1 put note")]
    [InlineData("v1 delete note")]
    [InlineData("v3 post note")]
    [InlineData("v3 patch note")]
    [InlineData("v3 delete note")]
    public async Task AnyOtherTreatment_NeedsTheTreatmentsScopeAlone(string write)
    {
        Present(
            new AuthContext { IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, ClientId = "an-app" },
            Scope.TreatmentsReadWrite);

        (await WriteAsync(write)).Should().NotBeOfType<ScopeForbiddenResult>();
        _writes.Should().Be(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task AMixedUpload_StoresTheRestAndMarksEachSwitchAtItsPlace(string version)
    {
        Present(
            new AuthContext { IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, ClientId = "an-app" },
            Scope.TreatmentsReadWrite);
        var recorder = new Mock<IRejectedUploadRecorder>();
        IReadOnlyList<BulkWriteRejection<Treatment>> kept = [];
        recorder
            .Setup(r => r.RecordTreatmentsAsync(It.IsAny<IReadOnlyList<BulkWriteRejection<Treatment>>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<BulkWriteRejection<Treatment>> refused, CancellationToken _) => kept = refused);
        string[] sent = [Under(NoteId, Note), Switch, Note, Under(SwitchId, Note), Under("507f1f77bcf86cd799439013", Note)];

        Send($"[{string.Join(',', sent)}]");
        var answer = version == "v1"
            ? (await V1(recorder.Object).CreateTreatments(Json($"[{string.Join(',', sent)}]"))).Result
            : (await V3(recorder.Object).CreateTreatments([.. sent.Select(Read)])).Result;

        var echoed = answer.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeAssignableTo<Treatment[]>().Subject;
        answer.Should().NotBeOfType<ScopeForbiddenResult>();
        echoed.Select(t => t.AdditionalProperties?.ContainsKey(TreatmentEcho.RefusalMember) == true)
            .Should().Equal(false, true, false, true, false);
        _stored.Should().HaveCount(3).And.OnlyContain(t => t.EventType == "Note" && t.Id != SwitchId);
        kept.Select(r => r.Index).Should().Equal(1, 3);
    }

    [Theory]
    [InlineData(Switch, null, false)]
    [InlineData(Note, null, true)]
    [InlineData(Note, "Profile Switch", false)]
    [InlineData(null, "Profile Switch", false)]
    [InlineData(null, "Note", true)]
    public async Task ASocketWrite_IsPermittedByWhatItSendsAndWhatItIsStoredOver(string? document, string? stored, bool permitted)
    {
        _treatments
            .Setup(t => t.GetWholeTreatmentToEditAsync(SwitchId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = SwitchId, EventType = stored, Mills = 1796119200000 });
        // A client can hold the document under the id it had before.
        _treatments.Setup(t => t.GetCurrentTreatmentIdAsync(NoteId, It.IsAny<CancellationToken>())).ReturnsAsync(SwitchId);
        var collection = new TreatmentSocketCollection(
            _treatments.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);
        var sent = document is null ? null : JsonNode.Parse(document)!.AsObject();

        var found = stored is null ? null : await collection.FindAsync(NoteId, CancellationToken.None);

        bool Permits(params string[] scopes) =>
            found?.Permits(sent, Scope.Normalize(scopes)) ?? collection.Permits(sent, Scope.Normalize(scopes));

        Permits(Scope.TreatmentsReadWrite).Should().Be(permitted);
        Permits(Scope.TreatmentsReadWrite, Scope.TherapyReadWrite).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"eventType":"Note","notes":"x"}""", true)]
    [InlineData($$"""{"eventType":"Note","notes":"x","_id":"{{NoteId}}"}""", true)]
    [InlineData($$"""{"eventType":"Note","notes":"x","_id":"{{SwitchId}}"}""", false)]
    [InlineData($$"""{"eventType":"Note","notes":"x","syncIdentifier":"{{SwitchId}}"}""", false)]
    [InlineData("""{"eventType":"<x>Profile Switch"}""", false)]
    public async Task ASocketAdd_IsPermittedByTheSwitchItsIdsName(string document, bool permitted)
    {
        // The caller's own reads do not find the switch, as under a history clamp.
        _treatments
            .Setup(t => t.GetWholeTreatmentToEditAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Treatment?)null);
        var collection = new TreatmentSocketCollection(
            _treatments.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);

        Task<bool> PermitsAdd(params string[] scopes) =>
            collection.PermitsAddAsync(JsonNode.Parse(document)!.AsObject(), Scope.Normalize(scopes), CancellationToken.None);

        (await PermitsAdd(Scope.TreatmentsReadWrite)).Should().Be(permitted);
        (await PermitsAdd(Scope.TreatmentsReadWrite, Scope.TherapyReadWrite)).Should().BeTrue();
    }

    private void Present(AuthContext caller, params string[] scopes)
    {
        _http.SetAuthContext(caller);
        _http.SetGrantedScopes(Scope.Normalize(scopes));
    }

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    private V1Treatments V1(IRejectedUploadRecorder? recorder = null) =>
        new(_treatments.Object, Processing, TimeProvider.System, NullLogger<V1Treatments>.Instance, recorder)
        {
            ControllerContext = new ControllerContext { HttpContext = _http },
        };

    private V3Treatments V3(IRejectedUploadRecorder? recorder = null) =>
        new(Processing, _treatments.Object, NullLogger<V3Treatments>.Instance, recorder)
        {
            ControllerContext = new ControllerContext { HttpContext = _http },
        };

    /// <summary>The body as the server buffered it, which a v3 write reads beside the bound document.</summary>
    private void Send(string body) => _http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

    private async Task<IActionResult?> WriteAsync(string write)
    {
        var v1 = V1();
        var v3 = V3();

        Send(write switch
        {
            "v3 post" or "v3 put" => Switch,
            "v3 post markup" or "v3 put markup" => Markup,
            "v3 post over a sync id" => Synced(Note),
            "v3 bulk" => $"[{Markup},{Switch}]",
            "v3 bulk markup" => $"[{Markup}]",
            "v3 bulk over a sync id" => $"[{Synced(Note)}]",
            _ => Note,
        });

        return write switch
        {
            "v1 post" => (await v1.CreateTreatments(Json(Switch))).Result,
            "v1 post batch" => (await v1.CreateTreatments(Json($"[{Markup},{Switch}]"))).Result,
            "v1 post over a switch" => (await v1.CreateTreatments(Json(Under(SwitchId, Note)))).Result,
            "v1 post note" => (await v1.CreateTreatments(Json(Note))).Result,
            "v1 put" => (await v1.SaveTreatments(Json(Under(NoteId, Switch)))).Result,
            "v1 put note" => (await v1.SaveTreatments(Json(Under(NoteId, Note)))).Result,
            "v1 put over a switch" => (await v1.SaveTreatments(Json(Under(SwitchId, Note)))).Result,
            "v1 put id" => (await v1.UpdateTreatment(SwitchId, Read(Note))).Result,
            "v1 delete" => await v1.DeleteTreatment(SwitchId),
            "v1 delete note" => await v1.DeleteTreatment(NoteId),
            "v3 post" => await v3.CreateTreatment(Read(Switch)),
            "v3 post note" => await v3.CreateTreatment(Read(Note)),
            "v3 bulk" => (await v3.CreateTreatments([Read(Markup), Read(Switch)])).Result,
            "v3 put" => await v3.UpdateTreatment(NoteId, Read(Switch)),
            "v3 put over a switch" => await v3.UpdateTreatment(SwitchId, Read(Note)),
            "v3 patch into a switch" => await v3.PatchTreatment(NoteId, Json("""{"eventType":"Profile Switch"}""")),
            "v3 patch a switch" => await v3.PatchTreatment(SwitchId, Json("""{"notes":"x"}""")),
            "v3 patch note" => await v3.PatchTreatment(NoteId, Json("""{"notes":"x"}""")),
            "v1 post over a sync id" => (await v1.CreateTreatments(Json(Synced(Note)))).Result,
            "v3 post markup" => await v3.CreateTreatment(Read(Markup)),
            "v3 post over a sync id" => await v3.CreateTreatment(Read(Synced(Note))),
            "v3 bulk markup" => (await v3.CreateTreatments([Read(Markup)])).Result,
            "v3 bulk over a sync id" => (await v3.CreateTreatments([Read(Synced(Note))])).Result,
            "v3 put markup" => await v3.UpdateTreatment(NoteId, Read(Markup)),
            "v3 patch into an effective switch" => await v3.PatchTreatment(NoteId, Json("""{"originalProfileName":"Night"}""")),
            "v3 delete" => await v3.DeleteTreatment(SwitchId, null, TombstoneStoreDoubles.LiveOnly()),
            "v3 delete note" => await v3.DeleteTreatment(NoteId, null, TombstoneStoreDoubles.LiveOnly()),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        };
    }

    private static string Under(string id, string document) => $$"""{"_id":"{{id}}",{{document[1..]}}""";

    private static string Synced(string document) => $$"""{"syncIdentifier":"{{SwitchId}}",{{document[1..]}}""";

    private static Treatment Read(string json) => JsonSerializer.Deserialize<Treatment>(json)!;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
}
