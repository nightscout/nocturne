using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>
/// A document is stored without a <c>secret</c> or <c>token</c> of its own, and its fingerprint does not change with that.
/// </summary>
[Trait("Category", "Unit")]
public class UploadedCredentialsTests
{
    private const string Credentials = """ "secret":"example-secret","token":{"a":1} """;
    private const string Kept = """ "Secret":"s","deviceToken":"d","pump":{"token":"p","secret":"q"},"extra":{"token":"n"} """;

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    public static TheoryData<Type> Documents() =>
        [typeof(Treatment), typeof(DeviceStatus), typeof(Activity), typeof(Profile), typeof(Entry)];

    private static object Read(Type type, string fields) =>
        JsonSerializer.Deserialize($$"""{"created_at":"2026-01-05T10:00:00Z",{{fields}}}""", type)!;

    private static JsonElement Written(object document) => JsonSerializer.SerializeToElement(document, document.GetType());

    [Theory]
    [MemberData(nameof(Documents))]
    public void A_whole_document_loses_its_own_credentials_and_nothing_else(Type type) =>
        ShouldKeepOnlyTheRest(type, Processing.PurifyDocument);

    [Theory]
    [MemberData(nameof(Documents))]
    public void A_changed_document_loses_them_whatever_the_change_names(Type type) =>
        ShouldKeepOnlyTheRest(type, document => Processing.SanitizeNamed(document, ["notes"]));

    private static void ShouldKeepOnlyTheRest(Type type, Action<object> process)
    {
        var document = Read(type, $"{Credentials},{Kept}");

        process(document);

        var written = Written(document);
        written.TryGetProperty("secret", out _).Should().BeFalse();
        written.TryGetProperty("token", out _).Should().BeFalse();
        written.GetProperty("Secret").GetString().Should().Be("s");
        written.GetProperty("deviceToken").GetString().Should().Be("d");
        written.GetProperty("extra").GetProperty("token").GetString().Should().Be("n");
        written.GetProperty("pump").GetProperty("token").GetString().Should().Be("p");
        written.GetProperty("pump").GetProperty("secret").GetString().Should().Be("q");
    }

    [Fact]
    public void Every_document_of_a_list_loses_them()
    {
        List<Treatment> treatments = [.. Enumerable.Range(0, 3).Select(_ => (Treatment)Read(typeof(Treatment), Credentials))];

        Processing.PurifyDocuments(treatments);

        treatments.Should().OnlyContain(t => t.AdditionalProperties!.Count == 0);
    }

    public static TheoryData<string> Sent() => [Credentials, """ "secret":null """, """ "token":"t","kept":1 """, """ "kept":1 """, """ "notes":"n" """];

    /// <summary>
    /// A connector takes a fingerprint before the credentials are removed and an import after, and rows keep those of
    /// before any were removed: were they to differ, a pull would be written over an edit made here.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sent))]
    public void The_fingerprints_of_a_pulled_document_stay_those_of_the_document_as_sent(string fields)
    {
        var treatment = (Treatment)Read(typeof(Treatment), fields);
        var activity = (Activity)Read(typeof(Activity), fields);
        string[] Fingerprints() =>
        [
            TreatmentDecomposer.UpstreamFingerprint(treatment), WriteBackFingerprint.Of(treatment),
            WriteBackFingerprint.Of(treatment.ShallowCopy()),
            ActivityDecomposer.UpstreamFingerprint(activity), WriteBackFingerprint.Of(activity),
        ];
        var asSent = Fingerprints();
        var asRead = treatment.ShallowCopy();

        for (var pass = 0; pass < 2; pass++)
        {
            Processing.PurifyDocument(treatment);
            Processing.PurifyDocument(activity);
            Fingerprints().Should().Equal(asSent);
            WriteBackFingerprint.Of(asRead).Should().Be(asSent[1], "a copy kept for a second publish is as it was read");
        }
    }

    [Fact]
    public void A_fingerprint_tells_a_credential_changed_at_the_source()
    {
        var before = WriteBackFingerprint.Of((Treatment)Read(typeof(Treatment), """ "token":"a" """));

        WriteBackFingerprint.Of((Treatment)Read(typeof(Treatment), """ "token":"b" """)).Should().NotBe(before);
    }
}
