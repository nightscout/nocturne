using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Services;

namespace Nocturne.API.Tests.Services;

public class GitHubIssueServiceTests
{
    [Fact]
    public void BuildIssueBody_BugTemplate_IncludesStepsAndExpectedActual()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Test bug",
            Description = "Something is broken",
            StepsToReproduce = "1. Open app\n2. Click button",
            ExpectedBehavior = "Should work",
            ActualBehavior = "Crashes",
            DiagnosticInfo = "{\"userAgent\":\"test\"}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("## Description");
        body.Should().Contain("Something is broken");
        body.Should().Contain("## Steps to Reproduce");
        body.Should().Contain("1. Open app");
        body.Should().Contain("**Expected:** Should work");
        body.Should().Contain("**Actual:** Crashes");
    }

    [Theory]
    [InlineData("ask @octocat", "ask @\u200Boctocat")]
    [InlineData("_@octocat_ and (@o/team)", "_@\u200Boctocat_ and (@\u200Bo/team)")]
    [InlineData("&#64;octocat &commat;octocat &#x40;octocat", "&#64;\u200Boctocat &commat;\u200Boctocat &#x40;\u200Boctocat")]
    [InlineData("mail me@night.example", "mail me@night.example")]
    [InlineData("see https://npm.example/package/@types/node", "see https://npm.example/package/@types/node")]
    [InlineData("5 @ 6", "5 @ 6")]
    public void BuildIssueBody_FreeTextNamesNobody(string written, string expected)
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Test bug",
            Description = "D: " + written,
            StepsToReproduce = "S: " + written,
            ExpectedBehavior = "E: " + written,
            ActualBehavior = "A: " + written,
            DiagnosticInfo = "I: " + written,
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("D: " + expected).And.Contain("S: " + expected)
            .And.Contain("E: " + expected).And.Contain("A: " + expected)
            .And.Contain("I: " + written);
        GitHubIssueService.BuildIssueBody(
                request with { Template = "data-issue", CgmSource = "C: " + written, TimeRange = "T: " + written }, [])
            .Should().Contain("C: " + expected).And.Contain("T: " + expected);
    }

    /// <summary>The time to read a report grows with its length, and the length counts before the text is read.</summary>
    [Theory]
    [InlineData("@", 60_000, true)]
    [InlineData("a@", 30_000, true)]
    [InlineData("https://a", 6_000, true)]
    [InlineData("@", 4_000_000, false)]
    public void Fits_ReadsALongReportInAMoment(string repeated, int count, bool fits)
    {
        var request = new CreateIssueRequest
        {
            Template = "feature",
            Title = "t",
            Description = string.Concat(Enumerable.Repeat(repeated, count)),
            DiagnosticInfo = "{}",
        };

        var answer = false;
        FluentActions.Invoking(() => { answer = GitHubIssueService.Fits(request, 0); }).ExecutionTime()
            .Should().BeLessThan(TimeSpan.FromSeconds(1));
        answer.Should().Be(fits);
    }

    [Fact]
    public void SanitizeFileName_KeepsTheEndOfALongName() =>
        GitHubIssueService.SanitizeFileName(new string('a', 5000) + ".png")
            .Should().EndWith(".png").And.Subject.Length.Should().BeLessThanOrEqualTo(60);

    [Fact]
    public void BuildIssueBody_FeatureTemplate_IncludesDescriptionOnly()
    {
        var request = new CreateIssueRequest
        {
            Template = "feature",
            Title = "New feature",
            Description = "I want dark mode",
            DiagnosticInfo = "{\"userAgent\":\"test\"}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("## Description");
        body.Should().Contain("I want dark mode");
        body.Should().NotContain("## Steps to Reproduce");
        body.Should().NotContain("**Expected:**");
        body.Should().NotContain("**Actual:**");
        body.Should().NotContain("**CGM Source:**");
    }

    [Fact]
    public void BuildIssueBody_DataIssueTemplate_IncludesCgmSourceAndTimeRange()
    {
        var request = new CreateIssueRequest
        {
            Template = "data-issue",
            Title = "Missing data",
            Description = "No readings showing",
            CgmSource = "Dexcom G7",
            TimeRange = "Last 24 hours",
            DiagnosticInfo = "{\"userAgent\":\"test\"}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("**CGM Source:** Dexcom G7");
        body.Should().Contain("**Time Range:** Last 24 hours");
    }

    [Fact]
    public void BuildIssueBody_WithImages_IncludesScreenshotSection()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Visual bug",
            Description = "Chart looks wrong",
            DiagnosticInfo = "{\"userAgent\":\"test\"}",
        };

        var imageUrls = new List<string>
        {
            "https://example.com/image1.png",
            "https://example.com/image2.png",
        };

        var body = GitHubIssueService.BuildIssueBody(request, imageUrls);

        body.Should().Contain("## Screenshots");
        body.Should().Contain("![screenshot](https://example.com/image1.png)");
        body.Should().Contain("![screenshot](https://example.com/image2.png)");
    }

    [Fact]
    public void BuildIssueBody_WithDiagnosticInfo_IncludesDetailsBlock()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Test",
            Description = "Test description",
            DiagnosticInfo = "{\"userAgent\":\"Chrome\",\"screenSize\":\"1920x1080\"}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("<details>");
        body.Should().Contain("<summary>Diagnostic Info</summary>");
        body.Should().Contain("```json");
        body.Should().Contain("\"userAgent\":\"Chrome\"");
        body.Should().Contain("</details>");
    }

    [Fact]
    public void BuildIssueBody_EmptyOptionalFields_OmitsSections()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Minimal bug",
            Description = "Something broken",
            DiagnosticInfo = "{}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("## Description");
        body.Should().NotContain("## Steps to Reproduce");
        body.Should().NotContain("**Expected:**");
        body.Should().NotContain("**Actual:**");
        body.Should().NotContain("## Screenshots");
    }

    [Fact]
    public void HasLocalPat_WhenConfigured_ReturnsTrue()
    {
        var options = Options.Create(new GitHubIssueOptions { IssuesPat = "ghp_test123" });
        var service = new GitHubIssueService(
            new Mock<IHttpClientFactory>().Object,
            options,
            NullLogger<GitHubIssueService>.Instance);

        service.HasLocalPat.Should().BeTrue();
    }

    [Fact]
    public void HasLocalPat_WhenEmpty_ReturnsFalse()
    {
        var options = Options.Create(new GitHubIssueOptions { IssuesPat = "" });
        var service = new GitHubIssueService(
            new Mock<IHttpClientFactory>().Object,
            options,
            NullLogger<GitHubIssueService>.Instance);

        service.HasLocalPat.Should().BeFalse();
    }

    [Fact]
    public void HasLocalPat_WhenNull_ReturnsFalse()
    {
        var options = Options.Create(new GitHubIssueOptions { IssuesPat = null });
        var service = new GitHubIssueService(
            new Mock<IHttpClientFactory>().Object,
            options,
            NullLogger<GitHubIssueService>.Instance);

        service.HasLocalPat.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, "ghp_test123", true)]
    [InlineData(true, null, false)]
    [InlineData(true, "", false)]
    [InlineData(false, "ghp_test123", false)]
    [InlineData(false, null, false)]
    public void AcceptsRelay_Needs_Both_The_Opt_In_And_A_Local_Pat(
        bool optedIn, string? pat, bool expected)
    {
        var service = new GitHubIssueService(
            new Mock<IHttpClientFactory>().Object,
            Options.Create(new GitHubIssueOptions { IssuesPat = pat, AcceptRelayedIssues = optedIn }),
            NullLogger<GitHubIssueService>.Instance);

        service.AcceptsRelay.Should().Be(expected);
    }

    [Fact]
    public void Defaults_RelayToTheAnonymousIngress_AndAcceptNoRelay()
    {
        var options = new GitHubIssueOptions();

        // /issues is [Authorize], and the relay carries no credential.
        options.RelayUrl.Should().Be("https://nocturne.run/api/v4/support/relay");
        options.AcceptRelayedIssues.Should().BeFalse();
        options.RelayReporter.Should().BeFalse();
        options.SupportContactEmail.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task RelayAsync_PostsTheFormToTheConfiguredUrl_WithNoCredential()
    {
        var requests = new List<(HttpRequestMessage Message, string Body)>();
        var handler = new StubHttpMessageHandler(async request =>
        {
            requests.Add((request, await request.Content!.ReadAsStringAsync()));
            return Respond(HttpStatusCode.Created,
                """{"issueNumber":5,"issueUrl":"https://github.com/o/r/issues/5"}""");
        });
        var service = CreateService(handler, opts =>
        {
            opts.IssuesPat = null;
            opts.RelayUrl = "https://relay.example/api/v4/support/relay";
        });

        using var content = new MultipartFormDataContent { { new StringContent("bug"), "template" } };
        var result = await service.RelayAsync(content, CancellationToken.None);

        result.IssueNumber.Should().Be(5);
        result.IssueUrl.Should().Be("https://github.com/o/r/issues/5");
        var (message, body) = requests.Should().ContainSingle().Subject;
        message.Method.Should().Be(HttpMethod.Post);
        message.RequestUri!.AbsoluteUri.Should().Be("https://relay.example/api/v4/support/relay");
        message.Headers.Authorization.Should().BeNull();
        body.Should().Contain("name=template");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task RelayAsync_RelayRefusal_Throws(HttpStatusCode status)
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(Respond(status, "{}")));
        var service = CreateService(handler, opts => opts.IssuesPat = null);

        using var content = new MultipartFormDataContent();
        var act = () => service.RelayAsync(content, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"Relay error: {status}");
    }

    [Fact]
    public void BuildIssueBody_DiagnosticInfoWithTripleBackticks_EscapesThem()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Test",
            Description = "Test",
            DiagnosticInfo = "some ```code``` here",
        };

        var body = GitHubIssueService.BuildIssueBody(request, []);

        body.Should().Contain("some ` ` `code` ` ` here");
        // The wrapping code fence should still be intact
        body.Should().Contain("```json");
    }

    [Fact]
    public void BuildIssueBody_ImagesAttachedButNotUploaded_NotesTheCount()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Visual bug",
            Description = "Chart looks wrong",
            DiagnosticInfo = "{}",
        };

        var body = GitHubIssueService.BuildIssueBody(request, [], attachedImageCount: 2);

        body.Should().NotContain("## Screenshots");
        body.Should().Contain("2 screenshot(s) were attached but could not be uploaded.");
    }

    [Fact]
    public void BuildIssueBody_AllImagesUploaded_HasNoUploadFailureNote()
    {
        var request = new CreateIssueRequest
        {
            Template = "bug",
            Title = "Visual bug",
            Description = "Chart looks wrong",
            DiagnosticInfo = "{}",
        };

        var body = GitHubIssueService.BuildIssueBody(
            request,
            ["https://example.com/image1.png"],
            attachedImageCount: 1);

        body.Should().Contain("## Screenshots");
        body.Should().NotContain("could not be uploaded");
    }

    [Theory]
    [InlineData("Screenshot 2026-07-16 at 15.54.43.png", "Screenshot2026-07-16at15.54.43.png")]
    [InlineData("../../evil.png", "....evil.png")]
    [InlineData("...", "screenshot")]
    [InlineData("", "screenshot")]
    public void SanitizeFileName_RestrictsToSafeCharacters(string input, string expected)
    {
        GitHubIssueService.SanitizeFileName(input).Should().Be(expected);
    }

    [Fact]
    public async Task CreateIssueAsync_WithImages_CommitsToAssetsBranchAndEmbedsUrls()
    {
        var requests = new List<(HttpRequestMessage Message, string Body)>();
        var handler = new StubHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            requests.Add((request, body));

            if (request.Method == HttpMethod.Put)
            {
                return Respond(HttpStatusCode.Created,
                    """{"content":{"download_url":"https://raw.githubusercontent.com/nightscout/nocturne/support-assets/screenshots/test.png"}}""");
            }

            return Respond(HttpStatusCode.Created,
                """{"number":123,"html_url":"https://github.com/nightscout/nocturne/issues/123"}""");
        });

        var service = CreateService(handler);
        var imageBytes = "fake-png-bytes"u8.ToArray();
        using var imageStream = new MemoryStream(imageBytes);
        var images = new List<(string, string, Stream)>
        {
            ("Screenshot 2026-07-16 at 15.54.43.png", "image/png", imageStream),
        };

        var result = await service.CreateIssueAsync(BugRequest(), images, CancellationToken.None);

        result.IssueNumber.Should().Be(123);
        result.IssueUrl.Should().Be("https://github.com/nightscout/nocturne/issues/123");

        var upload = requests.Should().ContainSingle(r => r.Message.Method == HttpMethod.Put).Subject;
        upload.Message.RequestUri!.AbsolutePath.Should().StartWith("/repos/nightscout/nocturne/contents/screenshots/");
        upload.Message.RequestUri.AbsolutePath.Should().EndWith("-Screenshot2026-07-16at15.54.43.png");
        using (var doc = JsonDocument.Parse(upload.Body))
        {
            doc.RootElement.GetProperty("branch").GetString().Should().Be("support-assets");
            doc.RootElement.GetProperty("content").GetString().Should()
                .Be(Convert.ToBase64String(imageBytes));
        }

        var issue = requests.Should().ContainSingle(r => r.Message.Method == HttpMethod.Post).Subject;
        issue.Message.RequestUri!.AbsolutePath.Should().Be("/repos/nightscout/nocturne/issues");
        issue.Body.Should().Contain(
            "https://raw.githubusercontent.com/nightscout/nocturne/support-assets/screenshots/test.png");
    }

    [Fact]
    public async Task CreateIssueAsync_AssetsBranchUnset_SkipsUploadAndNotesAttachments()
    {
        var requests = new List<(HttpMethod Method, string Body)>();
        var handler = new StubHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method, body));
            return Respond(HttpStatusCode.Created,
                """{"number":7,"html_url":"https://github.com/nightscout/nocturne/issues/7"}""");
        });

        var service = CreateService(handler, opts => opts.AssetsBranch = null);
        using var imageStream = new MemoryStream([1, 2, 3]);
        var images = new List<(string, string, Stream)>
        {
            ("shot.png", "image/png", imageStream),
        };

        var result = await service.CreateIssueAsync(BugRequest(), images, CancellationToken.None);

        result.IssueNumber.Should().Be(7);
        var issue = requests.Should().ContainSingle().Subject;
        issue.Method.Should().Be(HttpMethod.Post);
        issue.Body.Should().Contain("1 screenshot(s) were attached but could not be uploaded.");
    }

    [Fact]
    public async Task CreateIssueAsync_UploadFails_StillCreatesIssueWithNote()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                return Task.FromResult(Respond(HttpStatusCode.NotFound, """{"message":"Branch not found"}"""));
            }
            return Task.FromResult(Respond(HttpStatusCode.Created,
                """{"number":8,"html_url":"https://github.com/nightscout/nocturne/issues/8"}"""));
        });

        var service = CreateService(handler);
        using var imageStream = new MemoryStream([1, 2, 3]);
        var images = new List<(string, string, Stream)>
        {
            ("shot.png", "image/png", imageStream),
        };

        var result = await service.CreateIssueAsync(BugRequest(), images, CancellationToken.None);

        result.IssueNumber.Should().Be(8);
    }

    private static CreateIssueRequest BugRequest() => new()
    {
        Template = "bug",
        Title = "Visual bug",
        Description = "Chart looks wrong",
        DiagnosticInfo = "{}",
    };

    private static HttpResponseMessage Respond(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static GitHubIssueService CreateService(
        HttpMessageHandler handler,
        Action<GitHubIssueOptions>? configure = null)
    {
        var options = new GitHubIssueOptions { IssuesPat = "ghp_test123" };
        configure?.Invoke(options);

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        return new GitHubIssueService(
            factory.Object,
            Options.Create(options),
            NullLogger<GitHubIssueService>.Instance);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
