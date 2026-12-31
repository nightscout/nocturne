using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>The fingerprint of a pulled document does not change when its credentials are removed before it is stored.</summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerSentCredentialsTests
{
    private const string Credentials = """ "secret":"example-secret","token":{"a":1} """;

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    private static T Read<T>(string fields) =>
        JsonSerializer.Deserialize<T>($$"""{"created_at":"2026-01-05T10:00:00Z",{{fields}}}""")!;

    public static TheoryData<string> Sent() => [Credentials, """ "secret":null """, """ "token":"t","kept":1 """, """ "kept":1 """, """ "notes":"n" """];

    /// <summary>
    /// A connector takes a fingerprint before the credentials are removed and an import after, and rows keep those of
    /// before any were removed: were they to differ, a pull would be written over an edit made here.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sent))]
    public void The_fingerprints_of_a_pulled_document_stay_those_of_the_document_as_sent(string fields)
    {
        var treatment = Read<Treatment>(fields);
        var activity = Read<Activity>(fields);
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
        var before = WriteBackFingerprint.Of(Read<Treatment>(""" "token":"a" """));

        WriteBackFingerprint.Of(Read<Treatment>(""" "token":"b" """)).Should().NotBe(before);
    }
}
