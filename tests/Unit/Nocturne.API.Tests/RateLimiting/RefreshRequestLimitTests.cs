using System.Collections;
using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Models.OAuth;
using Nocturne.API.RateLimiting;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>
/// The limits of the token endpoint over a Kestrel socket: the middleware, the registered policies and an action that
/// binds the form as <see cref="OAuthController.Token"/> does.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RefreshRequestLimitTests : IAsyncLifetime
{
    private const int CodePermitLimit = 30;
    private const string Phone = "203.0.113.4";
    private const string AddressHeader = "X-Test-Address";

    private readonly RecordingLogs _logs = new();
    private readonly SemaphoreSlim _begun = new(0);
    private readonly SemaphoreSlim _ended = new(0);
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .ConfigureWebHost(web => web
                .UseKestrel(options =>
                {
                    ApiKestrelLimits.Configure(options);
                    options.Listen(IPAddress.Loopback, 0);
                    options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
                })
                .ConfigureServices(services =>
                {
                    services.AddRequestDecompression();
                    services.AddControllers().ConfigureApplicationPartManager(parts =>
                    {
                        parts.ApplicationParts.Clear();
                        parts.FeatureProviders.Add(new OnlyTokenEcho());
                    });
                    services.AddApiRateLimiting();
                })
                .Configure(app =>
                {
                    app.Use(async (context, next) =>
                    {
                        context.SetClientAddress(IPAddress.Parse(context.Request.Headers[AddressHeader].ToString()));
                        try
                        {
                            var running = next(context);
                            // After the call, so that the server has read the half of a body that breaks off.
                            _begun.Release();
                            await running;
                        }
                        finally
                        {
                            _ended.Release();
                        }
                    });
                    app.UseRouting();
                    app.UseMiddleware<RefreshRequestLimitMiddleware>();
                    app.UseRequestDecompression();
                    app.UseRateLimiter();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                }))
            .StartAsync();
        _client = new HttpClient { BaseAddress = Address() };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private Uri Address(bool http2 = false) =>
        new(_host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ElementAt(http2 ? 1 : 0));

    private static string Refresh(string token) => $"grant_type=refresh_token&refresh_token={token}&client_id=widget";

    private static string Code(string code = "a") => $"grant_type=authorization_code&code={code}";

    private static HttpContent Form(string body) => new StringContent(body, Encoding.ASCII, new MediaTypeHeaderValue("application/x-www-form-urlencoded"));

    private Task<HttpResponseMessage> SendAsync(string body, string address = Phone, string path = "token") =>
        SendAsync(Form(body), address, path);

    private Task<HttpResponseMessage> SendAsync(HttpContent content, string address = Phone, string path = "token") =>
        _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = content, Headers = { { AddressHeader, address } } });

    private async Task<HttpStatusCode> StatusAsync(string body, string address = Phone, string path = "token")
    {
        using var response = await SendAsync(body, address, path);
        return response.StatusCode;
    }

    /// <summary>How many of <paramref name="requests"/> are admitted, which must all come before the refused ones.</summary>
    private async Task<int> AdmittedAsync(int requests, Func<int, string> body, string address = Phone, string path = "token")
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < requests; i++)
            statuses.Add(await StatusAsync(body(i), address, path));

        var admitted = statuses.TakeWhile(s => s == HttpStatusCode.OK).Count();
        statuses.Skip(admitted).Should().OnlyContain(s => s == HttpStatusCode.TooManyRequests);
        return admitted;
    }

    [Fact]
    public async Task A_hundred_phones_behind_one_address_refresh_in_one_minute()
    {
        var statuses = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => StatusAsync(Refresh($"phone-{i}"))));

        statuses.Should().OnlyContain(s => s == HttpStatusCode.OK);
        RefreshRequestLimiter.AddressPermitLimit.Should().BeGreaterThanOrEqualTo(100);
    }

    [Fact]
    public async Task One_token_sent_too_often_is_refused_and_its_neighbors_are_not()
    {
        (await AdmittedAsync(RefreshRequestLimiter.PermitLimit + 2, _ => Refresh("loop"))).Should().Be(RefreshRequestLimiter.PermitLimit);

        using var refused = await SendAsync(Refresh("loop"));
        await refused.ShouldBeTheRateLimitProblemAsync();
        refused.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(RefreshRequestLimiter.Window);
        (await StatusAsync(Refresh("loop"), "198.51.100.9")).Should().Be(HttpStatusCode.TooManyRequests, "the token is the same wherever it is sent from");
        (await StatusAsync(Refresh("neighbor"))).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_token_in_a_loop_does_not_spend_the_allowance_of_its_address()
    {
        for (var i = 0; i < RefreshRequestLimiter.AddressPermitLimit + 50; i++)
            await StatusAsync(Refresh("loop"));

        (await AdmittedAsync(RefreshRequestLimiter.AddressPermitLimit, i => Refresh($"other-{i}")))
            .Should().Be(RefreshRequestLimiter.AddressPermitLimit - RefreshRequestLimiter.PermitLimit);
    }

    [Fact]
    public async Task A_new_token_for_each_refresh_meets_the_limit_of_the_address_and_leaves_no_more_entries()
    {
        (await AdmittedAsync(RefreshRequestLimiter.AddressPermitLimit + 200, i => Refresh($"rotated-{i}")))
            .Should().Be(RefreshRequestLimiter.AddressPermitLimit);

        TrackedTokens().Should().HaveCount(RefreshRequestLimiter.AddressPermitLimit, "a refused address is not looked up by its token");
        (await StatusAsync(Refresh("rotated-0"), "198.51.100.9")).Should().Be(HttpStatusCode.OK, "another address has its own");
    }

    [Fact]
    public async Task A_token_is_held_as_its_hash_and_is_in_no_log()
    {
        const string token = "wvUXbq3-a-token-to-look-for";
        for (var i = 0; i <= RefreshRequestLimiter.PermitLimit; i++)
            await StatusAsync(Refresh(token));

        TrackedTokens().Should().Equal(HashUtils.Sha256Hex(token));
        _logs.Lines.Should().NotBeEmpty();
        _logs.Lines.Should().NotContain(line => line.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refreshes_and_the_other_requests_do_not_spend_the_allowance_of_each_other()
    {
        (await AdmittedAsync(CodePermitLimit + 5, i => Refresh($"phone-{i}"))).Should().Be(CodePermitLimit + 5);
        (await AdmittedAsync(CodePermitLimit + 1, i => Code($"{i}"))).Should().Be(CodePermitLimit);
        (await StatusAsync("grant_type=urn:ietf:params:oauth:grant-type:device_code&device_code=a&client_id=b"))
            .Should().Be(HttpStatusCode.TooManyRequests);
        (await StatusAsync("token=a", path: "introspect")).Should().Be(HttpStatusCode.TooManyRequests);
        (await StatusAsync(Refresh("one-more"))).Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Bodies that name a refresh and are not plainly one, so the limit of the other requests counts them.</summary>
    public static TheoryData<string> NoPlainRefresh => new()
    {
        "",
        "refresh_token=N",
        "grant_type=&refresh_token=N",
        "grant_type=refresh_token",
        "grant_type=refresh_token&refresh_token=",
        "grant_type=refresh_token&refresh_token=%20",
        "grant_type=refresh_token&grant_type=refresh_token&refresh_token=N",
        "grant_type=refresh_token&grant_type=authorization_code&refresh_token=N",
        "grant_type=refresh_token&Grant_Type=authorization_code&refresh_token=N",
        "grant_type=refresh_token&refresh_token=N&refresh_token=other",
        "grant_type=refresh_token&refresh_token=N&REFRESH_TOKEN=other",
        "grant_type=Refresh_Token&refresh_token=N",
        "grant_type=refresh_token&refresh_token=N&request.grant_type=authorization_code&request.code=a",
        "grant_type=refresh_token&refresh_token=N&request%5Bgrant_type%5D=authorization_code&request%5Bcode%5D=a",
        "grant_type=refresh_token&refresh_token=N&request.refresh_token=other",
        "grant_type[]=refresh_token&refresh_token=N",
        "Request=x&grant_type=refresh_token&refresh_token=N",
        "grant_type=refresh_token&refresh_token=N" + string.Concat(Enumerable.Repeat("&a=b", 20)),
        "grant_type=refresh_token&refresh_token=N&pad=" + new string('x', RefreshRequestBody.MaxBytes),
    };

    [Theory]
    [MemberData(nameof(NoPlainRefresh))]
    public async Task A_body_that_is_not_plainly_a_refresh_falls_under_the_limit_of_the_other_requests(string body)
    {
        var distinct = 0;
        string Next() => body.Replace("=N", $"=token-{distinct++}", StringComparison.Ordinal);
        for (var i = 0; i < CodePermitLimit; i++)
            (await StatusAsync(Next())).Should().NotBe(HttpStatusCode.TooManyRequests);

        (await StatusAsync(Next())).Should().Be(HttpStatusCode.TooManyRequests);
        TrackedTokens().Should().BeEmpty();
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded; charset=utf-16")]
    [InlineData("application/x-www-form-urlencoded; charset=utf-7")]
    [InlineData("application/x-www-form-urlencoded; charset=nonsense")]
    public async Task A_body_in_another_encoding_falls_under_the_limit_of_the_other_requests(string contentType)
    {
        for (var i = 0; i <= CodePermitLimit; i++)
        {
            var content = new ByteArrayContent(Encoding.ASCII.GetBytes(Refresh($"token-{i}")));
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            using var response = await SendAsync(content);
            (response.StatusCode == HttpStatusCode.TooManyRequests).Should().Be(i == CodePermitLimit);
        }
    }

    public static TheoryData<bool, int> Bodies => new()
    {
        { false, 10 },
        { true, 10 },
        { false, RefreshRequestBody.MaxBytes - 200 },
        { true, RefreshRequestBody.MaxBytes - 200 },
        { false, 200_000 },
        { true, 200_000 },
    };

    [Fact]
    public async Task The_endpoint_still_reads_the_whole_body_over_http2()
    {
        foreach (var padding in new[] { 10, 200_000 })
        {
            var token = "t" + new string('p', padding);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Address(http2: true), "token"))
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new Trickle(Encoding.ASCII.GetBytes(Refresh(token))),
                Headers = { { AddressHeader, Phone } },
            };
            using var response = await _client.SendAsync(request);

            (await response.Content.ReadAsStringAsync()).Should().Be($"refresh_token|{token}|widget");
        }

        TrackedTokens().Should().Equal(HashUtils.Sha256Hex("t" + new string('p', 10)));
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task The_endpoint_still_reads_the_whole_body(bool chunked, int padding)
    {
        var token = "t+/ é" + new string('p', padding);
        foreach (var grantType in new[] { "refresh_token", "authorization_code" })
        {
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = grantType,
                ["refresh_token"] = token,
                ["client_id"] = "last",
            });
            HttpContent content = chunked ? new Trickle(await form.ReadAsByteArrayAsync()) : form;

            using var response = await SendAsync(content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Be($"{grantType}|{token}|last");
        }
    }

    [Fact]
    public async Task A_compressed_refresh_is_answered_and_falls_under_the_limit_of_the_other_requests()
    {
        for (var i = 0; i < CodePermitLimit; i++)
        {
            using var response = await SendAsync(Gzip(Refresh($"packed-{i}")));
            (await response.Content.ReadAsStringAsync()).Should().Be($"refresh_token|packed-{i}|widget");
        }

        using var refused = await SendAsync(Gzip(Refresh("packed")));
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        TrackedTokens().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, null, 4 * RefreshRequestBody.MaxBytes)]
    [InlineData(RefreshRequestBody.MaxBytes + 1, null, 0)]
    [InlineData(100, "gzip", 0)]
    public async Task A_body_that_is_large_or_compressed_is_not_read_to_find_a_token(int? length, string? encoding, int read)
    {
        var context = new DefaultHttpContext();
        var body = new EndlessZeros();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = length;
        context.Request.Headers.ContentEncoding = encoding;
        context.Request.Body = body;

        (await RefreshRequestBody.PeekTokenAsync(context.Request, CancellationToken.None)).Should().BeNull();

        body.Read.Should().BeLessThanOrEqualTo(read);
    }

    [Fact]
    public async Task A_request_that_is_aborted_as_the_patience_ends_does_not_throw_on_the_timer()
    {
        var context = new DefaultHttpContext();
        var reader = new AbortedReader();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Features.Set<IRequestBodyPipeFeature>(reader);

        (await RefreshRequestBody.PeekTokenAsync(context.Request, CancellationToken.None)).Should().BeNull();

        reader.Cancelled.Should().BeTrue();
    }

    /// <summary>A client that hangs up in the middle of its body leaves the server and the limits as they were.</summary>
    [Fact]
    public async Task A_body_that_breaks_off_counts_for_no_token()
    {
        using (await HalfARequestAsync())
        {
            // Kestrel can drop the request of a client that is gone before it reads the headers.
            (await _begun.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the server waits for the rest of the body");
        }

        (await _ended.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue("the server is done with the broken request");

        (await StatusAsync(Refresh("whole"))).Should().Be(HttpStatusCode.OK);
        TrackedTokens().Should().Equal(HashUtils.Sha256Hex("whole"));
    }

    /// <summary>Without its own patience the peek would hold each of these for the minute the server allows.</summary>
    [Fact]
    public async Task A_body_that_never_ends_is_soon_counted_by_the_limit_of_the_other_requests()
    {
        var sockets = await Task.WhenAll(Enumerable.Range(0, CodePermitLimit + 1).Select(_ => HalfARequestAsync()));
        try
        {
            var answers = sockets.Select(s => new StreamReader(s.GetStream()).ReadLineAsync()).ToList();
            var first = await (await Task.WhenAny(answers)).WaitAsync(RefreshRequestBody.Patience * 4);

            first.Should().Contain("429");
            answers.Count(a => a.IsCompleted).Should().Be(1, "the endpoint waits for the body of the others, as it did");
        }
        finally
        {
            foreach (var socket in sockets)
                socket.Dispose();
        }
    }

    private async Task<TcpClient> HalfARequestAsync()
    {
        var socket = new TcpClient();
        await socket.ConnectAsync(Address().Host, Address().Port);
        await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /token HTTP/1.1\r\nHost: x\r\n{AddressHeader}: {Phone}\r\n"
            + "Content-Type: application/x-www-form-urlencoded\r\nContent-Length: 500\r\n\r\ngrant_type=refresh_token&refresh_token=half"));
        return socket;
    }

    [Fact]
    public void Only_the_token_endpoint_counts_refreshes_by_their_token()
    {
        typeof(OAuthController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<LimitRefreshesByTokenAttribute>() is not null)
            .Should().ContainSingle().Which.Should().BeSameAs(typeof(OAuthController).GetMethod(nameof(OAuthController.Token)));
        typeof(OAuthController).GetMethod(nameof(OAuthController.Token))!
            .GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName.Should().Be(ServiceRegistrationExtensions.OAuthTokenRateLimitPolicy);
    }

    /// <summary>The keys the token limiter holds memory for. The runtime offers no count of them.</summary>
    private IReadOnlyList<string> TrackedTokens()
    {
        var limiter = Field(_host.Services.GetRequiredService<RefreshRequestLimiter>(), "_tokens");
        return [.. ((IDictionary)Field(limiter, "_limiters")).Keys.Cast<string>()];

        static object Field(object of, string name) =>
            of.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(of)!;
    }

    private static HttpContent Gzip(string body)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.ASCII.GetBytes(body));
        var content = new ByteArrayContent(packed.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    /// <summary>A body with no length, in pieces that split its fields.</summary>
    private sealed class Trickle : HttpContent
    {
        private readonly byte[] _body;

        public Trickle(byte[] body)
        {
            _body = body;
            Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var piece in _body.Chunk(Math.Max(7, _body.Length / 10)))
            {
                await stream.WriteAsync(piece);
                await stream.FlushAsync();
                await Task.Delay(2);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class EndlessZeros : MemoryStream
    {
        public long Read { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Read += buffer.Length;
            buffer.Span.Clear();
            return ValueTask.FromResult(buffer.Length);
        }
    }

    /// <summary>The reader of an aborted request: a cancel throws the abort, and so does the read a moment later.</summary>
    private sealed class AbortedReader : PipeReader, IRequestBodyPipeFeature
    {
        private readonly TaskCompletionSource<ReadResult> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; private set; }

        public PipeReader Reader => this;

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => new(_read.Task);

        public override void CancelPendingRead()
        {
            Cancelled = true;
            _read.SetException(new IOException("aborted"));
            throw new IOException("aborted");
        }

        public override bool TryRead(out ReadResult result) => throw new NotSupportedException();

        public override void AdvanceTo(SequencePosition consumed) => throw new NotSupportedException();

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => throw new NotSupportedException();

        public override void Complete(Exception? exception = null)
        {
        }
    }

    private sealed class OnlyTokenEcho : ControllerFeatureProvider, IApplicationFeatureProvider<ControllerFeature>
    {
        void IApplicationFeatureProvider<ControllerFeature>.PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(TokenEchoController).GetTypeInfo());
    }

    private sealed class RecordingLogs : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{formatter(state, exception)} {exception}"));

        public void Dispose()
        {
        }
    }
}

/// <summary>Answers what it bound, with the attributes and the parameter of <see cref="OAuthController.Token"/>.</summary>
[Route("")]
public sealed class TokenEchoController : ControllerBase
{
    [HttpPost("token")]
    [EnableRateLimiting(ServiceRegistrationExtensions.OAuthTokenRateLimitPolicy)]
    [LimitRefreshesByToken]
    [Consumes("application/x-www-form-urlencoded")]
    public string Token([FromForm] OAuthTokenRequest request) => $"{request.GrantType}|{request.RefreshToken}|{request.ClientId}";

    [HttpPost("introspect")]
    [EnableRateLimiting(ServiceRegistrationExtensions.OAuthTokenRateLimitPolicy)]
    public string Introspect() => "";
}
