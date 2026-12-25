using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>
/// A document is stored without a <c>secret</c> or <c>token</c> of its own.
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
}
