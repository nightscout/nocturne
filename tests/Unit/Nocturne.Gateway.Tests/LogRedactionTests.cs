using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Xunit;

namespace Nocturne.Gateway.Tests;

// Some routes carry a credential as a path segment, so no log record may name a request path.
public sealed class LogRedactionTests
{
    private const string Token = "tok-4f9c1d2b7a8e";

    // What the AppHost sets for the gateway, beside the routes. Without the levels it is what
    // the image does alone.
    private static Dictionary<string, string?> ProductionConfiguration(Uri destination, bool appHostLevels = true)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:all:ClusterId"] = "destination",
            ["ReverseProxy:Routes:all:Match:Path"] = "/{**catch-all}",
            ["ReverseProxy:Clusters:destination:Destinations:d:Address"] = destination.ToString(),
        };
        if (appHostLevels)
        {
            configuration["Logging:LogLevel:Yarp"] = "Warning";
            configuration["Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics"] = "Warning";
        }

        return configuration;
    }

    private static void MapOk(WebApplication destination) => destination.MapGet("/{**path}", () => "ok");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_proxied_request_logs_nothing_that_names_its_path(bool appHostLevels)
    {
        var records = new CapturingLoggerProvider();
        await using var fixture = await GatewayFixture.StartAsync(
            MapOk,
            destination => ProductionConfiguration(destination, appHostLevels),
            configureLogging: logging => logging.AddProvider(records));
        using var client = new HttpClient { BaseAddress = fixture.GatewayUri };

        using var response = await client.GetAsync($"/wrapped-link/{Token}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        records.Texts.Should().NotContain(text => text.Contains(Token));
        records.Texts.Should().Contain(
            text => text.Contains("Now listening"),
            "only the request categories are quieted, not every category");
    }

    [Fact]
    public async Task A_proxy_error_logs_nothing_that_names_the_path()
    {
        var records = new CapturingLoggerProvider();
        await using var fixture = await GatewayFixture.StartAsync(
            MapOk,
            _ => ProductionConfiguration(new Uri("http://127.0.0.1:1")),
            configureLogging: logging => logging.AddProvider(records));
        using var client = new HttpClient { BaseAddress = fixture.GatewayUri };

        using var response = await client.GetAsync($"/wrapped-link/{Token}");

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        records.Texts.Should().NotBeEmpty("the failed proxy attempt is logged at Warning");
        records.Texts.Should().NotContain(text => text.Contains(Token));
    }

    // The hosting scope of every record holds the request path, so the only provider writes none.
    [Fact]
    public async Task The_only_log_output_is_a_console_that_prints_no_scopes()
    {
        await using var fixture = await GatewayFixture.StartAsync(MapOk, destination => ProductionConfiguration(destination));

        var providers = fixture.Gateway.Services.GetServices<ILoggerProvider>().ToList();
        var formatter = fixture.Gateway.Services
            .GetRequiredService<IOptionsMonitor<SimpleConsoleFormatterOptions>>()
            .CurrentValue;

        providers.Should().ContainSingle().Which.Should().BeOfType<ConsoleLoggerProvider>();
        formatter.IncludeScopes.Should().BeFalse();
    }

    [Fact]
    public async Task Configuration_can_still_raise_a_category_the_gateway_quiets()
    {
        var records = new CapturingLoggerProvider();
        await using var fixture = await GatewayFixture.StartAsync(
            MapOk,
            destination =>
            {
                var configuration = ProductionConfiguration(destination);
                configuration["Logging:LogLevel:Microsoft.AspNetCore"] = "Information";
                configuration.Remove("Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics");
                return configuration;
            },
            configureLogging: logging => logging.AddProvider(records));
        using var client = new HttpClient { BaseAddress = fixture.GatewayUri };

        using var response = await client.GetAsync("/anything");

        records.Texts.Should().Contain(text => text.Contains("Request starting"));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _texts = [];

        public IReadOnlyList<string> Texts
        {
            get
            {
                lock (_texts)
                {
                    return [.. _texts];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Capture(this);

        public void Dispose()
        {
        }

        private sealed class Capture(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner._texts)
                {
                    owner._texts.Add(formatter(state, exception) + exception);
                }
            }
        }
    }
}
