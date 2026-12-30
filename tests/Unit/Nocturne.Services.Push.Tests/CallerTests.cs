using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Services.Push.Tests;

[Trait("Category", "Unit")]
public class CallerTests : PushServiceTest
{
    [Fact]
    public async Task A_request_without_the_key_of_a_caller_is_refused_before_its_body_is_read()
    {
        var service = await StartAsync();
        AuthenticationHeaderValue?[] wrong =
        [
            null,
            new("Bearer", NewKey()),
            new("Bearer", CallerKey[..^1]),
            new("Bearer", CallerKey + "0"),
            new("Bearer", CallerKey.ToLowerInvariant()),
            new("Bearer"),
            new("Basic", CallerKey),
        ];

        foreach (var header in wrong)
        {
            service.DefaultRequestHeaders.Authorization = header;
            using var response = await PostAsync(service, "not a request");
            (await RefusalAsync(response, HttpStatusCode.Unauthorized)).Should().Be(PushRefusals.UnknownCaller);
        }

        Apple.Connections.Should().Be(0);
    }

    [Fact]
    public async Task A_key_whose_digest_begins_or_ends_as_that_of_the_caller_is_refused()
    {
        var service = await StartAsync();
        var right = Digest(CallerKey);

        foreach (var place in new[] { 0, right.Length - 1 })
        {
            string wrong;
            do
                wrong = NewKey();
            while (Digest(wrong)[place] != right[place]);

            service.DefaultRequestHeaders.Authorization = new("Bearer", wrong);
            using var response = await service.PostAsJsonAsync(PushRoutes.Push, Widget());
            (await RefusalAsync(response, HttpStatusCode.Unauthorized)).Should().Be(PushRefusals.UnknownCaller);
        }

        Apple.Connections.Should().Be(0);

        static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }

    [Fact]
    public async Task A_key_from_a_file_with_a_line_end_works()
    {
        var service = await StartAsync(Settings(("Push:Callers:hosted:Keys:0", CallerKey + "\n")));

        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
    }

    [Fact]
    public async Task A_caller_can_have_the_old_and_the_new_key_at_the_same_time()
    {
        var next = NewKey();
        var service = await StartAsync(Settings(("Push:Callers:hosted:Keys:1", next)));

        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
        service.DefaultRequestHeaders.Authorization = new("Bearer", next);
        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("too-short-to-be-a-key")]
    public async Task Without_a_key_every_request_is_refused_and_the_start_says_so(string? key)
    {
        var service = await StartAsync(Settings(("Push:Callers:hosted:Keys:0", key)));

        Logs.Logger.Warnings.Should().Contain(line => line.Contains("No caller has a key"));
        foreach (var sent in new[] { key, CallerKey })
        {
            service.DefaultRequestHeaders.Remove("Authorization");
            service.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {sent}");
            using var response = await service.PostAsJsonAsync(PushRoutes.Push, Widget());
            (await RefusalAsync(response, HttpStatusCode.Unauthorized)).Should().Be(PushRefusals.UnknownCaller);
        }

        (await service.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_key_that_two_callers_have_belongs_to_one_of_them_and_the_start_says_so()
    {
        await StartAsync(Settings(("Push:Callers:relay:Keys:0", CallerKey)));

        Logs.Logger.Warnings.Should().ContainSingle(line => line.Contains("has the same one"));
    }

    [Fact]
    public async Task One_caller_over_its_limit_for_a_minute_does_not_stop_another()
    {
        var otherKey = NewKey();
        var service = await StartAsync(Settings(
            ("Push:Callers:relay:Keys:0", otherKey), ("Push:Limits:PerMinutePerCaller", "2")));
        await AnswerAsync(service);
        await AnswerAsync(service);

        using var third = await service.PostAsJsonAsync(PushRoutes.Push, Widget());

        (await RefusalAsync(third, HttpStatusCode.TooManyRequests)).Should().Be(PushRefusals.TooManyRequests);
        third.Headers.RetryAfter!.Delta.Should().BePositive().And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        Apple.Received.Should().HaveCount(2);
        service.DefaultRequestHeaders.Authorization = new("Bearer", otherKey);
        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
    }

    [Theory]
    [InlineData("Push:Limits:AtOncePerCaller", true)]
    [InlineData("Push:Limits:AtOnce", false)]
    public async Task Requests_at_once_have_a_limit_for_each_caller_and_for_all(string limit, bool otherGetsIn)
    {
        var otherKey = NewKey();
        var service = await StartAsync(Settings(("Push:Callers:relay:Keys:0", otherKey), (limit, "1")));
        var held = new TaskCompletionSource<AppleAnswer?>();
        Apple.Answer = _ => held.Task;
        var first = AnswerAsync(service);
        await Eventually.UntilAsync("the first push", () => Apple.Received.Count == 1);

        using var second = await service.PostAsJsonAsync(PushRoutes.Push, Widget());
        (await RefusalAsync(second, HttpStatusCode.TooManyRequests)).Should().Be(PushRefusals.TooManyRequests);
        second.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1));

        Apple.Answer = null;
        using var other = new HttpRequestMessage(HttpMethod.Post, PushRoutes.Push) { Content = JsonContent.Create(Widget()) };
        other.Headers.Authorization = new("Bearer", otherKey);
        using var answer = await service.SendAsync(other);
        answer.StatusCode.Should().Be(otherGetsIn ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests);

        held.SetResult(null);
        (await first).Outcome.Should().Be(PushOutcomes.Accepted);
        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted, "the room is free again");
    }

    [Theory]
    [InlineData("Push:Limits:AtOncePerCaller")]
    [InlineData("Push:Limits:AtOnce")]
    public async Task A_request_that_found_no_room_does_not_count_for_the_minute(string limit)
    {
        var service = await StartAsync(Settings((limit, "1"), ("Push:Limits:PerMinutePerCaller", "2")));
        var held = new TaskCompletionSource<AppleAnswer?>();
        Apple.Answer = _ => held.Task;
        var first = AnswerAsync(service);
        await Eventually.UntilAsync("the first push", () => Apple.Received.Count == 1);
        for (var i = 0; i < 3; i++)
        {
            using var refused = await service.PostAsJsonAsync(PushRoutes.Push, Widget());
            await RefusalAsync(refused, HttpStatusCode.TooManyRequests);
        }

        held.SetResult(null);
        await first;

        (await AnswerAsync(service)).Outcome.Should().Be(PushOutcomes.Accepted);
    }

    [Fact]
    public async Task A_limit_that_is_not_above_zero_is_an_error_at_the_start_that_names_it()
    {
        await this.Awaiting(_ => StartAsync(Settings(("Push:Limits:AtOnce", "0"))))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage("*Push:Limits*");
    }
}
