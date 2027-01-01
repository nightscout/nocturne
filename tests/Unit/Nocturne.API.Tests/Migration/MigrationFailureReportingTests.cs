using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using static Nocturne.API.Tests.Migration.MigrationJobHarness;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// What a run reports when the source will not answer. Every collection pull ends on a short page,
/// so a rejection that merely stops the loop is indistinguishable from "no more data": a run whose
/// every fetch was refused used to finish Completed with zero records and no message, which reads
/// as "my Nightscout is empty" to the person who ran it. The cause has to reach them in words they
/// can act on — a wrong secret and an unreachable host need entirely different fixes.
/// </summary>
public class MigrationFailureReportingTests
{
    private const string ApiSecretMessage = "Nightscout rejected the API secret.";
    private const string UnreachableMessage = "Could not reach your Nightscout server.";
    private const string RefusedMessage = "Nightscout refused the request.";

    private const string NotNightscoutMessage = "Nothing at that address answered as Nightscout.";

    private const string ServerErrorMessage =
        "Nightscout answered with a server error (500). It may be down or restarting; try again shortly.";

    private sealed class ThrowingHost(Func<Exception> fail) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw fail();
    }

    private static HttpMessageHandler UnreachableHost() =>
        new ThrowingHost(() => new HttpRequestException("No such host is known."));

    private sealed class DroppedBody : Stream
    {
        private bool _prefixSent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_prefixSent)
                throw new IOException("Connection reset by peer.");
            _prefixSent = true;
            return Encoding.UTF8.GetBytes("[{\"date\":1", buffer.AsSpan(offset, count));
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StalledBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static MigrationJobService BuildService(IServiceProvider provider) =>
        MigrationJobHarness.CreateService(provider);

    private static TestMigrationConnectionRequest TestRequest(string? apiSecret = "secret") => new()
    {
        Mode = MigrationMode.Api,
        NightscoutUrl = "https://example-nightscout.invalid",
        NightscoutApiSecret = apiSecret,
    };

    private static Task<MigrationJobStatus> RunWithSecretAsync(IServiceProvider provider, params string[] collections) =>
        MigrationJobHarness.RunAsync(provider, onCreated: null, collections, apiSecret: "secret");

    /// <summary>
    /// A site can be readable without a secret, so a run sent with none is told one is needed, not
    /// that one was rejected.
    /// </summary>
    [Fact]
    public async Task A_refusal_of_a_run_with_no_secret_asks_for_one()
    {
        var handler = new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
            ? Json(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.Unauthorized));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, onCreated: null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(NightscoutMessages.ApiSecretMissing) && !m.Contains("rejected"));
    }

    [Fact]
    public async Task The_connection_test_with_no_secret_asks_for_one_when_refused()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.Unauthorized)));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest(apiSecret: null));

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().Be(MigrationConnectionFailure.ApiSecretMissing);
    }

    [Fact]
    public async Task The_connection_test_with_a_secret_says_it_was_rejected_when_refused_with_401()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.Unauthorized)));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest(apiSecret: "secret"));

        result.Failure.Should().Be(MigrationConnectionFailure.ApiSecretRejected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task The_connection_test_names_a_403_a_refusal_whether_or_not_a_secret_was_sent(string? secret)
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.Forbidden)));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest(apiSecret: secret));

        result.Failure.Should().Be(MigrationConnectionFailure.Refused);
    }

    [Fact]
    public async Task A_failed_run_stores_the_name_of_the_exception_and_not_its_message()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
                ? Json(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.InternalServerError)));

        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], new ExceptionLog());

        status.State.Should().Be(MigrationJobState.Failed);
        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        (await db.MigrationRuns.AsNoTracking().SingleAsync()).ErrorMessage.Should().Be(nameof(MigrationFailureCause.Status));
    }

    [Fact]
    public async Task A_completed_run_stores_only_the_counts_of_what_was_left()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v2/authorization/subjects" => Json(HttpStatusCode.Forbidden),
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        await MigrationJobHarness.RunAsync(provider, "subjects", "entries");

        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        (await db.MigrationRuns.AsNoTracking().SingleAsync()).ErrorMessage.Should().Be("1 skipped");
    }

    [Fact]
    public async Task A_rejected_api_secret_on_the_first_page_fails_the_run()
    {
        // The count endpoint is absent, as it is on older Nightscout versions, so the rejection
        // has to be caught by the page loop rather than by the count probe.
        var handler = new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
            ? Json(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.Unauthorized));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log, apiSecret: "secret");

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(ApiSecretMessage) && m.Contains("leave it blank"));
        status.CollectionProgress.Values.Sum(c => c.DocumentsMigrated).Should().Be(0);
    }

    [Fact]
    public async Task A_rejected_api_secret_while_counting_fails_the_run_rather_than_reading_as_zero()
    {
        var handler = new RoutedNightscout(_ => Json(HttpStatusCode.Unauthorized));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log, apiSecret: "secret");

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(ApiSecretMessage));
    }

    [Fact]
    public async Task A_host_that_never_answers_fails_the_run_as_unreachable()
    {
        await using var provider = MigrationJobHarness.BuildProvider(UnreachableHost());
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(UnreachableMessage) && !m.Contains("secret"));
    }

    public static TheoryData<string, HttpMessageHandler, MigrationFailureCause> SourcesThatFailTheFirstRequests() => new()
    {
        { "401", new RoutedNightscout(_ => Json(HttpStatusCode.Unauthorized, $"\"{Leak}\"")), MigrationFailureCause.ApiSecretRejected },
        { "403", new RoutedNightscout(_ => Json(HttpStatusCode.Forbidden, $"\"{Leak}\"")), MigrationFailureCause.ApiSecretRejected },
        { "no connection", new ThrowingHost(() => new HttpRequestException($"No connection to {Leak}")), MigrationFailureCause.Unreachable },
        { "no answer", new ThrowingHost(() => new TaskCanceledException(Leak)), MigrationFailureCause.Unreachable },
        {
            "wrong name",
            new ThrowingHost(() => new Nocturne.Infrastructure.Outbound.OutboundRefusedException($"Could not find '{Leak}'.")),
            MigrationFailureCause.Unreachable
        },
        { "500", new RoutedNightscout(_ => Json(HttpStatusCode.InternalServerError, $"\"{Leak}\"")), MigrationFailureCause.Status },
    };

    [Theory]
    [MemberData(nameof(SourcesThatFailTheFirstRequests), DisableDiscoveryEnumeration = true)]
    public async Task A_run_that_fails_at_its_first_requests_serves_its_cause_and_no_address_or_secret(
        string source, HttpMessageHandler handler, MigrationFailureCause expected)
    {
        await using var provider = MigrationJobHarness.BuildProvider(handler);

        var live = await MigrationJobHarness.RunAsync(
            provider, null, ["entries"], new ExceptionLog(), nightscoutUrl: "https://hunter2.example", apiSecret: "hunter2-secret");

        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        var run = await db.MigrationRuns.AsNoTracking().SingleAsync();
        var stored = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);
        var info = MigrationJob.InfoFromRecord(run);

        live.State.Should().Be(MigrationJobState.Failed, source);
        new[] { live.FailureCause, stored.FailureCause, info.FailureCause }.Should().AllBeEquivalentTo(expected, source);
        Served(live).Should().NotContain("hunter2");
        Served(stored).Should().NotContain("hunter2");
        Served(info with { SourceDescription = null }).Should().NotContain("hunter2");
    }

    [Fact]
    public async Task A_source_that_answers_every_request_with_an_error_fails_the_run_with_all_its_collections()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.InternalServerError)));

        var status = await MigrationJobHarness.RunAsync(provider);

        status.State.Should().Be(MigrationJobState.Failed);
        status.FailureCause.Should().Be(MigrationFailureCause.Status);
    }

    [Theory]
    [InlineData(nameof(MigrationJobState.Failed), nameof(MigrationFailureCause.NotSent), MigrationFailureCause.NotSent)]
    [InlineData(nameof(MigrationJobState.Failed), nameof(MigrationFailureCause.Unknown), null)]
    [InlineData(nameof(MigrationJobState.Failed), "Could not reach " + Leak, null)]
    [InlineData(nameof(MigrationJobState.Failed), "HttpRequestException", null)]
    [InlineData(nameof(MigrationJobState.Failed), "1", null)]
    [InlineData(nameof(MigrationJobState.Failed), "NotSent, Status", null)]
    [InlineData(nameof(MigrationJobState.Failed), null, null)]
    [InlineData(nameof(MigrationJobState.Completed), nameof(MigrationFailureCause.Status), null)]
    public void A_run_record_serves_only_a_known_cause_of_a_failed_run(
        string state, string? stored, MigrationFailureCause? expected)
    {
        var run = new MigrationRunEntity { State = state, ErrorMessage = stored };

        MigrationJob.StatusFromRecord(run, DateTime.UtcNow).FailureCause.Should().Be(expected);
        MigrationJob.InfoFromRecord(run).FailureCause.Should().Be(expected);
    }

    [Fact]
    public async Task A_refusal_by_the_outbound_guard_keeps_its_own_wording()
    {
        // The migration client is a guarded connector client, so a mistyped host is refused before
        // the socket opens. Its message says which of "not found" and "forbidden address" happened;
        // the generic unreachable wording would throw that away.
        var handler = new ThrowingHost(() => new Nocturne.Infrastructure.Outbound.OutboundRefusedException(
            "Could not find 'mynightscout.xyx'. Check the address is spelled correctly and that the site is online."));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith("Could not find 'mynightscout.xyx'."));
    }

    [Theory]
    [InlineData(1_000, true)]
    [InlineData(1_001, false)]
    public async Task A_read_takes_an_answer_up_to_its_limit(int size, bool taken)
    {
        // Sent without a length, as a chunked or compressed answer is.
        using var client = new HttpClient(new RoutedNightscout(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnsizedStream(size)),
        }));

        var text = () => MigrationJob.ReadFromSourceAsync(
            client, "https://ns.example/x", "x", CancellationToken.None, maxBytes: 1_000);
        var page = () => MigrationJob.ReadPageFromSourceAsync<Treatment>(
            client, "https://ns.example/x", "x", CancellationToken.None, maxBytes: 1_000);

        if (taken)
        {
            (await text()).Should().HaveLength(size);
            (await page()).Should().BeEmpty();
            return;
        }

        (await text.Should().ThrowAsync<MigrationSourceException>()).Which.Cause.Should().Be(MigrationFailureCause.Internal);
        (await page.Should().ThrowAsync<MigrationSourceException>()).Which.Cause.Should().Be(MigrationFailureCause.Internal);
    }

    /// <summary>An empty JSON array padded to a size it does not tell.</summary>
    private sealed class UnsizedStream(int size) : MemoryStream(
        System.Text.Encoding.UTF8.GetBytes("[]".PadRight(size)))
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task The_connection_test_reports_a_rejected_secret()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.Unauthorized)));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest());

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().Be(MigrationConnectionFailure.ApiSecretRejected);
    }

    /// <summary>
    /// The connection test asks for /api/v1/status, which every Nightscout serves, so a 404 there
    /// is about the address rather than about anything the site is missing.
    /// </summary>
    [Fact]
    public async Task The_connection_test_reads_a_404_as_a_wrong_address()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new RoutedNightscout(_ => Json(HttpStatusCode.NotFound)));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest());

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().Be(MigrationConnectionFailure.SourceError);
    }

    [Fact]
    public async Task The_connection_test_reports_an_unreachable_host()
    {
        await using var provider = MigrationJobHarness.BuildProvider(UnreachableHost());

        var result = await BuildService(provider).TestConnectionAsync(TestRequest());

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().Be(MigrationConnectionFailure.Unreachable);
    }

    [Fact]
    public async Task A_forbidden_response_is_a_refusal_and_not_just_a_status()
    {
        // Nightscout answers 401 for a secret it does not recognise, so a 403 is as likely to be an
        // IP rule or a proxy in front of the site. Naming the secret, or printing the bare number,
        // both send the person somewhere they cannot fix it.
        var handler = new RoutedNightscout(_ => Json(HttpStatusCode.Forbidden));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(RefusedMessage) && !m.Contains("403") && !m.Contains("API_SECRET"));
    }

    [Fact]
    public async Task A_rejected_count_fails_the_run_even_when_the_pages_would_have_succeeded()
    {
        // The count runs before any collection, so nothing else may be relied on to notice the
        // rejection: with the pages answering normally, only the count step can fail this run.
        var handler = new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
            ? Json(HttpStatusCode.Unauthorized)
            : Json(HttpStatusCode.OK));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log, apiSecret: "secret");

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(ApiSecretMessage));
    }

    [Fact]
    public async Task A_user_cancelling_mid_fetch_is_not_reported_as_an_unreachable_server()
    {
        MigrationJob? running = null;
        var handler = new ThrowingHost(() =>
        {
            running!.Cancel();
            return new TaskCanceledException("The operation was canceled.");
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(
            provider, job => running = job, ["entries"]);

        status.State.Should().Be(MigrationJobState.Cancelled);
        status.CollectionProgress.Values.Should().OnlyContain(c => c.FailureCause == null);
    }

    [Fact]
    public async Task An_error_on_the_first_collection_with_nothing_imported_fails_the_run()
    {
        var handler = new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
            ? Json(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.InternalServerError));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(ServerErrorMessage);
    }

    /// <summary>
    /// An old Nightscout that never served a collection answers 404 for it. The import reaches
    /// that route by name, so the 404 is about the collection and not about the site address.
    /// </summary>
    [Fact]
    public async Task A_collection_that_is_not_there_is_reported_by_its_status_not_as_a_wrong_address()
    {
        var handler = new RoutedNightscout(_ => Json(HttpStatusCode.NotFound));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["entries"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages[^1].Should().Be("Nightscout answered 404 for entries.");
    }

    [Fact]
    public async Task A_read_only_secret_skips_subjects_without_putting_the_run_at_fault()
    {
        // Nightscout's admin routes refuse a read-only secret, and that is the ordinary way a
        // hosted site is configured — so this must not put a fault on an otherwise clean import.
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v2/authorization/subjects" => Json(HttpStatusCode.Forbidden),
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "subjects", "entries");

        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress["subjects"].SkipCause.Should().Be(MigrationSkipCause.NeedsAdminSecret);
        status.CollectionProgress["subjects"].FailureCause.Should().BeNull();
        status.HasUnimportedCollections.Should().BeTrue();
        status.HasFailures.Should().BeFalse();
    }

    [Fact]
    public async Task A_subjects_route_that_errors_is_still_a_failure_rather_than_a_skip()
    {
        // Only the credential case is ordinary. A 500 there is a fault, and calling it a skip
        // would hide it behind the same untroubled wording.
        var handler = new RoutedNightscout(path => path == "/api/v2/authorization/subjects"
            ? Json(HttpStatusCode.InternalServerError)
            : Json(HttpStatusCode.NotFound));

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "subjects");

        status.CollectionProgress["subjects"].SkipCause.Should().BeNull();
        status.CollectionProgress["subjects"].FailureCause.Should().Be(MigrationFailureCause.Status);
    }

    [Fact]
    public async Task A_skipped_collection_is_not_taken_as_proof_the_source_is_healthy()
    {
        // Subjects is skipped before entries is tried. If the skip counted as a clean completion,
        // the entries failure would look like a partial success and the run would report Completed
        // with nothing imported at all.
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v2/authorization/subjects" => Json(HttpStatusCode.Forbidden),
            _ => Json(HttpStatusCode.InternalServerError),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "subjects", "entries");

        status.State.Should().Be(MigrationJobState.Failed);
    }

    [Fact]
    public async Task Subjects_does_not_tolerate_a_server_it_cannot_reach()
    {
        await using var provider = MigrationJobHarness.BuildProvider(UnreachableHost());
        var log = new ExceptionLog();
        var status = await MigrationJobHarness.RunAsync(provider, null, ["subjects"], log);

        status.State.Should().Be(MigrationJobState.Failed);
        log.Messages.Should().Contain(m => m.StartsWith(UnreachableMessage));
    }

    [Fact]
    public async Task A_host_that_dies_mid_run_abandons_the_rest_and_says_so_once()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            "/api/v1/treatments.json" => throw new HttpRequestException("Connection timed out."),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(
            provider, "entries", "treatments", "profile", "food", "activity");

        status.State.Should().Be(MigrationJobState.Completed);
        status.HasFailures.Should().BeTrue();
        status.HasUnimportedCollections.Should().BeTrue();
        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Unreachable);

        // The connection failed once; recording it once is the point of abandoning the rest.
        status.CollectionProgress.Values.Count(c => c.FailureCause is not null).Should().Be(1);
        status.CollectionProgress["profile"].FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_source_with_no_profile_endpoint_skips_the_profile_step()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "entries", "profile");

        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress["profile"].FailureCause.Should().BeNull();
        status.CollectionProgress["profile"].SkipCause.Should().Be(MigrationSkipCause.NoProfileEndpoint);
    }

    [Fact]
    public async Task A_connection_dropping_mid_page_is_reported_as_unreachable()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            "/api/v1/treatments.json" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DroppedBody()),
            },
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "entries", "treatments");

        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Unreachable);
    }

    [Fact]
    public async Task A_page_whose_body_stalls_times_out_as_unreachable()
    {
        var handler = new RoutedNightscout(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledBody()),
        });
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://example-nightscout.invalid"),
            Timeout = TimeSpan.FromMilliseconds(200),
        };

        using var job = new CancellationTokenSource(Eventually.DefaultPatience);
        var read = () => MigrationJob.ReadPageFromSourceAsync<Treatment>(
            client, "/api/v1/treatments.json", "treatments", job.Token);

        (await read.Should().ThrowAsync<MigrationSourceException>())
            .Which.Cause.Should().Be(MigrationFailureCause.Unreachable);
    }

    [Fact]
    public async Task A_rejection_arriving_after_data_does_not_repeat_the_api_secret_advice()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            "/api/v1/treatments.json" => Json(HttpStatusCode.Unauthorized),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(
            provider, "entries", "treatments", "profile");

        status.State.Should().Be(MigrationJobState.Completed);

        // The secret plainly works — it fetched the entries — so telling them to check it is wrong.
        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.PartialAccess);
    }

    [Fact]
    public async Task A_collection_Nocturne_cannot_store_is_named_without_leaking_the_exception()
    {
        // A malformed page reaches the collection loop as a JsonException; its text is a parser
        // position, which tells whoever ran the import nothing they can act on.
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            "/api/v1/treatments.json" => Json(HttpStatusCode.OK, "{ not json"),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "entries", "treatments");

        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Internal);
    }

    [Fact]
    public void Per_collection_outcomes_survive_a_round_trip_through_the_run_record()
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            CollectionOutcomes = """
                [{"collectionName":"entries","totalDocuments":9,"documentsMigrated":9,"documentsFailed":0,"isComplete":true,"failureCause":null},
                 {"collectionName":"treatments","totalDocuments":0,"documentsMigrated":0,"documentsFailed":0,"isComplete":true,"failureCause":"Status"}]
                """,
        };

        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);

        status.CollectionProgress["entries"].DocumentsMigrated.Should().Be(9);
        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Status);
    }

    [Fact]
    public void A_run_record_whose_outcomes_cannot_be_read_falls_back_to_the_count_columns()
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            EntriesMigrated = 4,
            TreatmentsMigrated = 2,
            CollectionOutcomes = "{ not an outcome array",
        };

        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);

        status.CollectionProgress["entries"].DocumentsMigrated.Should().Be(4);
        status.CollectionProgress["treatments"].DocumentsMigrated.Should().Be(2);
    }

    [Theory]
    [InlineData("""[{"collectionName":"subjects","isComplete":true,"skipCause":"NeedsAdminSecret"}]""", false)]
    [InlineData("""[{"collectionName":"treatments","isComplete":true,"failureCause":"Status"}]""", true)]
    [InlineData(null, false)]
    public void History_marks_a_run_at_fault_only_when_a_collection_failed(string? outcomes, bool expected)
    {
        // The settings page colours a history entry off this: history carries no per-collection
        // detail, so a skip-only run and a failed one would otherwise look identical to it.
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            CollectionOutcomes = outcomes,
        };

        MigrationJob.InfoFromRecord(run).HasFailures.Should().Be(expected);
    }

    [Fact]
    public void History_marks_a_failed_run_at_fault_even_with_no_collection_outcomes()
    {
        // A run rejected while counting never reaches a collection, so nothing records a reason.
        var run = new MigrationRunEntity { State = nameof(MigrationJobState.Failed) };

        MigrationJob.InfoFromRecord(run).HasFailures.Should().BeTrue();
    }

    [Fact]
    public async Task One_collection_failing_after_another_imported_is_reported_without_failing_the_run()
    {
        var handler = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            "/api/v1/treatments.json" => Json(HttpStatusCode.InternalServerError),
            _ => Json(HttpStatusCode.NotFound),
        });

        await using var provider = MigrationJobHarness.BuildProvider(handler);
        var status = await MigrationJobHarness.RunAsync(provider, "entries", "treatments");

        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress["entries"].DocumentsMigrated.Should().Be(1);
        status.CollectionProgress["entries"].FailureCause.Should().BeNull();
        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Status);
        status.HasUnimportedCollections.Should().BeTrue();
    }

    private const string Leak = "mongodb://owner:hunter2@db.example.invalid/nightscout";

    private static string Served(object dto) => System.Text.Json.JsonSerializer.Serialize(dto);

    [Fact]
    public async Task A_connection_test_that_throws_reports_the_generic_failure_and_not_the_exception_text()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            new ThrowingHost(() => new InvalidOperationException($"Could not connect to {Leak}")));

        var result = await BuildService(provider).TestConnectionAsync(TestRequest());

        result.Failure.Should().Be(MigrationConnectionFailure.Failed);
        Served(result).Should().NotContain("hunter2").And.NotContain("mongodb://");
    }

    [Theory]
    [InlineData(MigrationMode.Api, null, null, null, MigrationConnectionFailure.NightscoutUrlMissing)]
    [InlineData(MigrationMode.Api, "ftp://nightscout.example", null, null, MigrationConnectionFailure.NightscoutUrlInvalid)]
    [InlineData(MigrationMode.MongoDb, null, null, "nightscout", MigrationConnectionFailure.MongoConnectionStringMissing)]
    [InlineData(MigrationMode.MongoDb, null, Leak, null, MigrationConnectionFailure.MongoDatabaseNameMissing)]
    public async Task A_connection_test_missing_what_it_needs_names_which_input(
        MigrationMode mode, string? url, string? mongo, string? database, MigrationConnectionFailure expected)
    {
        await using var provider = MigrationJobHarness.BuildProvider(UnreachableHost());

        var result = await BuildService(provider).TestConnectionAsync(new TestMigrationConnectionRequest
        {
            Mode = mode,
            NightscoutUrl = url,
            MongoConnectionString = mongo,
            MongoDatabaseName = database,
        });

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().Be(expected);
        Served(result).Should().NotContain("hunter2");
    }

    [Fact]
    public void A_failed_run_record_serves_no_failure_text_in_its_status_or_its_history_entry()
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Failed),
            ErrorMessage = $"Could not connect to {Leak} Inner: refused",
        };

        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);
        var info = MigrationJob.InfoFromRecord(run);

        status.HasFailures.Should().BeTrue();
        info.HasFailures.Should().BeTrue();
        Served(status).Should().NotContain("hunter2");
        Served(info).Should().NotContain("hunter2");
    }

    [Theory]
    [InlineData(nameof(MigrationJobState.Completed), "1 of 2 collections imported, 1 skipped.", true)]
    [InlineData(nameof(MigrationJobState.Completed), null, false)]
    [InlineData(nameof(MigrationJobState.Failed), "The import failed.", false)]
    public void A_run_record_says_it_has_unimported_collections_only_when_it_completed_with_a_note(
        string state, string? note, bool expected)
    {
        var run = new MigrationRunEntity { State = state, ErrorMessage = note };

        MigrationJob.StatusFromRecord(run, DateTime.UtcNow).HasUnimportedCollections.Should().Be(expected);
        MigrationJob.InfoFromRecord(run).HasUnimportedCollections.Should().Be(expected);
    }

    [Fact]
    public void Outcomes_an_earlier_build_stored_with_text_and_no_cause_read_as_the_unknown_cause()
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            CollectionOutcomes = $$"""
                [{"collectionName":"treatments","isComplete":true,"failureReason":"Could not connect to {{Leak}}"},
                 {"collectionName":"subjects","isComplete":true,"skippedReason":"Skipped: needs an admin API secret."}]
                """,
        };

        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);

        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Unknown);
        status.CollectionProgress["subjects"].SkipCause.Should().Be(MigrationSkipCause.Unknown);
        status.HasFailures.Should().BeTrue();
        Served(status).Should().NotContain("hunter2").And.NotContain("admin API secret");
    }

    /// <summary>
    /// A run from before a lost page had a cause says so once as many documents failed as a page holds. A run since
    /// says it itself, so its failed documents were refused and are not to be imported again.
    /// </summary>
    [Theory]
    [InlineData(999, "", false)]
    [InlineData(1000, "", true)]
    [InlineData(10000, "", true)]
    [InlineData(10000, ",\"givesStoreFailures\":true", false)]
    public void An_earlier_run_that_lost_a_page_asks_for_a_new_import(int failed, string marker, bool asks)
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            CollectionOutcomes = $$"""
                [{"collectionName":"entries","isComplete":true,"documentsMigrated":25,"documentsFailed":{{failed}},"failureCause":null{{marker}}},
                 {"collectionName":"treatments","isComplete":true,"documentsMigrated":4,"documentsFailed":2,"failureCause":null}]
                """,
        };

        var info = MigrationJob.InfoFromRecord(run);
        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);

        info.DocumentsMigrated.Should().Be(29);
        info.DocumentsFailed.Should().Be(failed + 2);
        (info.HasFailures, info.HasUnimportedCollections).Should().Be((asks, asks));
        (status.HasFailures, status.HasUnimportedCollections).Should().Be((asks, asks));
        status.CollectionProgress["entries"].FailureCause.Should().Be(asks ? MigrationFailureCause.Unknown : null);
        status.CollectionProgress["treatments"].FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_run_whose_documents_were_all_refused_does_not_ask_for_a_new_import()
    {
        var handler = new RoutedNightscout(path => path == "/api/v1/entries.json"
            ? Json(HttpStatusCode.OK, """[{"_id":"a","date":1770000000000}]""")
            : Json(HttpStatusCode.NotFound));
        await using var provider = MigrationJobHarness.BuildProvider(
            handler, entryOutcome: _ => new Nocturne.Core.Models.V4.DecompositionResult { RefusedAlone = 1500 });
        await MigrationJobHarness.RunAsync(provider, "entries");

        await using var db = await provider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        var run = await db.MigrationRuns.AsNoTracking().SingleAsync();

        MigrationJob.InfoFromRecord(run).DocumentsFailed.Should().Be(1500);
        MigrationJob.InfoFromRecord(run).HasFailures.Should().BeFalse();
    }

    [Fact]
    public void Outcomes_that_hold_a_cause_keep_it_beside_the_stored_text()
    {
        var run = new MigrationRunEntity
        {
            State = nameof(MigrationJobState.Completed),
            CollectionOutcomes = """
                [{"collectionName":"treatments","isComplete":true,"failureReason":"old text","failureCause":"Status"},
                 {"collectionName":"subjects","isComplete":true,"skippedReason":"old text","skipCause":"NoProfileEndpoint"}]
                """,
        };

        var status = MigrationJob.StatusFromRecord(run, DateTime.UtcNow);

        status.CollectionProgress["treatments"].FailureCause.Should().Be(MigrationFailureCause.Status);
        status.CollectionProgress["subjects"].SkipCause.Should().Be(MigrationSkipCause.NoProfileEndpoint);
    }

    [Fact]
    public async Task A_live_run_says_it_has_unimported_collections_only_when_it_completed_with_some()
    {
        var clean = new RoutedNightscout(path => path switch
        {
            "/api/v1/entries.json" => Json(HttpStatusCode.OK, """[{"date":1770000000000}]"""),
            _ => Json(HttpStatusCode.NotFound),
        });
        await using var cleanProvider = MigrationJobHarness.BuildProvider(clean);
        var cleanStatus = await MigrationJobHarness.RunAsync(cleanProvider, "entries");

        var failing = new RoutedNightscout(path => path.StartsWith("/api/v1/count/")
            ? Json(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.InternalServerError));
        await using var failingProvider = MigrationJobHarness.BuildProvider(failing);
        var failedStatus = await MigrationJobHarness.RunAsync(failingProvider, "entries");

        cleanStatus.State.Should().Be(MigrationJobState.Completed);
        cleanStatus.HasUnimportedCollections.Should().BeFalse();
        failedStatus.State.Should().Be(MigrationJobState.Failed);
        failedStatus.HasUnimportedCollections.Should().BeFalse();
    }
}
