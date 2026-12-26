using System.Text.Json;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>
/// Nightscout v15.0.9's <c>checkConditions</c>: AAPS reads these strings to decide whether to restart
/// its client, so each one and their order are its contract.
/// </summary>
[Trait("Category", "Unit")]
public class LegacySocketConditionsTests
{
    private static readonly LegacySocketPermissions WritesEverything = new(Read: true, Write: true, WriteTreatment: true);

    private static string? Refusal(
        LegacySocketEvent socketEvent, string message, bool authorized = true, LegacySocketPermissions? permissions = null) =>
        LegacySocketConditions.Refusal(
            socketEvent, JsonDocument.Parse(message).RootElement, authorized, permissions ?? WritesEverything);

    [Theory]
    [InlineData("[]")]
    [InlineData("\"treatments\"")]
    [InlineData("null")]
    public void A_message_that_is_not_an_object_is_an_invalid_request(string message)
    {
        Refusal(LegacySocketEvent.DbAdd, message, authorized: false).Should().Be("Invalid request");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"collection":"settings"}""")]
    [InlineData("""{"collection":["treatments"]}""")]
    public void A_collection_the_socket_does_not_write_is_the_wrong_collection_before_authorization_is_asked(string message)
    {
        Refusal(LegacySocketEvent.DbAdd, message, authorized: false).Should().Be("Wrong collection");
    }

    [Fact]
    public void A_socket_that_has_not_authorized_is_not_authorized()
    {
        Refusal(LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{}}""", authorized: false)
            .Should().Be("Not authorized");
    }

    [Theory]
    [InlineData("treatments", true, false)]
    [InlineData("entries", false, true)]
    [InlineData("devicestatus", false, true)]
    public void A_write_the_credential_may_not_make_is_not_permitted(string collection, bool write, bool writeTreatment)
    {
        Refusal(
                LegacySocketEvent.DbAdd,
                $$$"""{"collection":"{{{collection}}}","data":{}}""",
                permissions: new LegacySocketPermissions(Read: true, write, writeTreatment))
            .Should().Be("Not permitted");
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    [InlineData("activity")]
    public void Each_collection_upstreams_socket_writes_is_written_with_the_write_permission(string collection)
    {
        Refusal(LegacySocketEvent.DbAdd, $$$"""{"collection":"{{{collection}}}","data":{}}""").Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_an_authenticated_caller_has_scopes_to_write_with(bool authenticated)
    {
        var granted = Scope.Normalize([Scope.FullAccess]);

        var permissions = LegacySocketPermissions.Of(granted, authenticated);

        permissions.WriteScopes.Should().BeEquivalentTo(authenticated ? granted : new HashSet<string>());
        permissions.Write.Should().Be(authenticated);
        permissions.WriteTreatment.Should().Be(authenticated);
    }

    [Fact]
    public void Treatments_need_only_the_treatment_write()
    {
        Refusal(
                LegacySocketEvent.DbAdd,
                """{"collection":"treatments","data":{"eventType":"Note"}}""",
                permissions: new LegacySocketPermissions(Read: false, Write: false, WriteTreatment: true))
            .Should().BeNull();
    }

    [Theory]
    [InlineData("""{"collection":"treatments"}""")]
    [InlineData("""{"collection":"treatments","data":null}""")]
    [InlineData("""{"collection":"treatments","data":[{},"x"]}""")]
    [InlineData("""{"collection":"treatments","data":{"NSCLIENT_ID":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"insulin":[1]}}""")]
    [InlineData("""{"collection":"treatments","data":{"eventType":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"carbs":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"percent":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"absolute":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"duration":{"$ne":null}}}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":"not a date"}}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":8640000000000001}}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":-8640000000000001}}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":{"$gt":""}}}""")]
    [InlineData("""{"collection":"devicestatus","data":{"created_at":{"$gt":""}}}""")]
    [InlineData("""{"collection":"devicestatus","data":{"NSCLIENT_ID":{"$ne":null}}}""")]
    [InlineData("""{"collection":"profile","data":{"NSCLIENT_ID":{"$ne":null}}}""")]
    [InlineData("""{"collection":"profile","data":{"startDate":{"$exists":true}}}""")]
    [InlineData("""{"collection":"food","data":{"_id":{"$ne":null}}}""")]
    public void A_dbAdd_whose_dedup_fields_are_not_scalars_is_invalid_data(string message)
    {
        Refusal(LegacySocketEvent.DbAdd, message).Should().Be("Invalid data");
    }

    [Theory]
    [InlineData("""{"collection":"treatments","data":[]}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":1764759600000,"insulin":null}}""")]
    [InlineData("""{"collection":"treatments","data":{"created_at":8640000000000000}}""")]
    [InlineData("""{"collection":"food","data":{"name":{"en":"Toast"}}}""")]
    [InlineData("""{"collection":"food","data":{"_id":null,"name":"Toast"}}""")]
    [InlineData("""{"collection":"devicestatus","data":[{"NSCLIENT_ID":12},{"_id":"5f"}]}""")]
    public void A_dbAdd_of_documents_with_scalar_dedup_fields_passes(string message)
    {
        Refusal(LegacySocketEvent.DbAdd, message).Should().BeNull();
    }

    [Theory]
    [InlineData(LegacySocketEvent.DbUpdate, """{"collection":"treatments","data":{}}""")]
    [InlineData(LegacySocketEvent.DbUpdateUnset, """{"collection":"treatments","_id":null,"data":{}}""")]
    [InlineData(LegacySocketEvent.DbRemove, """{"collection":"treatments","_id":{"$ne":""}}""")]
    public void An_update_or_removal_without_a_scalar_id_is_missing_its_id(LegacySocketEvent socketEvent, string message)
    {
        Refusal(socketEvent, message).Should().Be("Missing or invalid _id");
    }

    [Theory]
    [InlineData(LegacySocketEvent.DbUpdate, """{"collection":"treatments","_id":"a"}""")]
    [InlineData(LegacySocketEvent.DbUpdateUnset, """{"collection":"treatments","_id":5,"data":[]}""")]
    public void An_update_without_an_object_to_apply_is_invalid_data(LegacySocketEvent socketEvent, string message)
    {
        Refusal(socketEvent, message).Should().Be("Invalid data");
    }

    [Fact]
    public void The_checks_run_in_upstreams_order()
    {
        var unpermitted = new LegacySocketPermissions(Read: true, Write: false, WriteTreatment: false);

        Refusal(LegacySocketEvent.DbRemove, """{"collection":"x"}""", authorized: false).Should().Be("Wrong collection");
        Refusal(LegacySocketEvent.DbRemove, """{"collection":"food"}""", authorized: false).Should().Be("Not authorized");
        Refusal(LegacySocketEvent.DbRemove, """{"collection":"food"}""", permissions: unpermitted).Should().Be("Not permitted");
        Refusal(LegacySocketEvent.DbRemove, """{"collection":"food"}""").Should().Be("Missing or invalid _id");
        Refusal(LegacySocketEvent.DbRemove, """{"collection":"food","_id":"a"}""").Should().BeNull();
    }

    [Theory]
    [InlineData("""{"_id":"5f0c"}""", "5f0c")]
    [InlineData("""{"_id":17}""", "17")]
    [InlineData("""{"_id":true}""", null)]
    [InlineData("""{}""", null)]
    public void The_id_is_read_as_text_when_it_is_a_string_or_a_number(string message, string? expected)
    {
        LegacySocketConditions.IdOf(JsonDocument.Parse(message).RootElement).Should().Be(expected);
    }
}
