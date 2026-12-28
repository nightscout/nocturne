#pragma warning disable ASPIREPIPELINES001

using System.Text.RegularExpressions;
using Aspire.Hosting.Pipelines;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Tests.Publishing;

public class HomeAssistantAppTests
{
    private static readonly string[] Secrets = ["INSTANCE_KEY", "POSTGRES_APP_PASSWORD", "POSTGRES_PASSWORD", "WATCHTOWER_API_TOKEN"];

    private static readonly Dictionary<string, string> Defaults = new()
    {
        ["POSTGRES_USERNAME"] = "nocturne",
        ["PAGE_COUNTS_ENABLED"] = "",
        ["NOCTURNE_INSTALL_TYPE"] = "docker",
    };

    private const string Caddyfile = """
        {
        	on_demand_tls {
        		ask http://nocturne-api:8080/api/v4/platform/tls-authorize
        	}
        }
        """;

    private const string Compose = """
        services:
          nocturne-postgres-server:
            command: ["-c", "max_connections=130"]
            environment:
              POSTGRES_USER: "${POSTGRES_USERNAME}"
              POSTGRES_PASSWORD: "${POSTGRES_PASSWORD}"
            expose: ["5432"]
          nocturne-api:
            environment:
              HTTP_PORTS: "8080"
              INSTANCE_KEY: "${INSTANCE_KEY}"
              ConnectionStrings__nocturne-postgres: "Host=nocturne-postgres-server;Port=5432;Password=${POSTGRES_APP_PASSWORD}"
              WEB_URL: "http://nocturne-web:8000"
              BASE_DOMAIN: "${BASE_DOMAIN}"
              Telemetry__PageCounts__Enabled: "${PAGE_COUNTS_ENABLED}"
              NOCTURNE_INSTALL_TYPE: "${NOCTURNE_INSTALL_TYPE}"
              ReleaseCheck__Watchtower__Token: "${WATCHTOWER_API_TOKEN}"
            expose: ["8080"]
          nocturne-web:
            environment:
              PORT: "8000"
              NOCTURNE_API_URL: "http://nocturne-api:8080"
              DISCORD_BOT_TOKEN: "${DISCORD_BOT_TOKEN:-}"
            expose: ["8000"]
          gateway:
            environment:
              REVERSEPROXY__CLUSTERS__cluster_nocturne-web__HTTPREQUEST__ACTIVITYTIMEOUT: "00:05:00"
              REVERSEPROXY__ROUTES__route0__MATCH__PATH: "/api/{**catch-all}"
              REVERSEPROXY__ROUTES__route0__CLUSTERID: "cluster_nocturne-web"
              REVERSEPROXY__ROUTES__route0__TRANSFORMS__0__X-Forwarded: "Off"
              REVERSEPROXY__ROUTES__route0__TRANSFORMS__0__HeaderPrefix: "X-Forwarded-"
              REVERSEPROXY__ROUTES__route0__TRANSFORMS__1__RequestHeaderOriginalHost: "True"
              REVERSEPROXY__ROUTES__route1__MATCH__PATH: "/api/oauth/{**catch-all}"
              REVERSEPROXY__ROUTES__route1__CLUSTERID: "cluster_nocturne-api"
              REVERSEPROXY__ROUTES__route2__MATCH__PATH: "/{**catchall}"
              REVERSEPROXY__ROUTES__route2__CLUSTERID: "cluster_nocturne-web"
              REVERSEPROXY__ROUTES__route3__MATCH__PATH: "/pebble"
              REVERSEPROXY__ROUTES__route3__CLUSTERID: "cluster_nocturne-api"
              REVERSEPROXY__ROUTES__route4__MATCH__PATH: "/api/v1/{**catch-all}"
              REVERSEPROXY__ROUTES__route4__MATCH__HEADERS__0__NAME: "Cookie"
              REVERSEPROXY__ROUTES__route4__MATCH__HEADERS__0__MODE: "NotExists"
              REVERSEPROXY__ROUTES__route4__MATCH__HEADERS__0__ISCASESENSITIVE: "False"
              REVERSEPROXY__ROUTES__route4__CLUSTERID: "cluster_nocturne-api"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__0__X-Forwarded: "Off"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__0__HeaderPrefix: "X-Forwarded-"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__1__RequestHeaderOriginalHost: "True"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__2__RequestHeaderRemove: "X-Instance-Key"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__3__RequestHeaderRemove: "X-Instance-Service"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__4__RequestHeaderRemove: "X-Nocturne-Client-Ip"
              REVERSEPROXY__ROUTES__route4__TRANSFORMS__5__RequestHeaderRemove: "X-Nocturne-Client-Ip-Signature"
              REVERSEPROXY__CLUSTERS__cluster_nocturne-api__DESTINATIONS__destination1__ADDRESS: "http://nocturne-api"
              REVERSEPROXY__CLUSTERS__cluster_nocturne-web__DESTINATIONS__destination1__ADDRESS: "http://nocturne-web"
              NOCTURNE_API_HTTP: "http://nocturne-api:8080"
            expose: ["5000"]
        """;

    private static readonly WebImage Web = new(
        "24",
        new Dictionary<string, string> { ["NODE_ENV"] = "production", ["BODY_SIZE_LIMIT"] = "44M" },
        "RUN node -e \"import('zod')\"",
        "11.5.0");

    private static readonly MigrationBaseline Baseline = new("20270101000000_LastOfTheRelease", "v0.5.0");

    private static IReadOnlyDictionary<string, string> Render(string compose = Compose, string caddyfile = Caddyfile)
        => HomeAssistantApp.Render(compose, Defaults, Secrets, caddyfile, Web, Baseline).Files;

    private static Dictionary<string, string> Env(string file)
        => file.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .ToDictionary(line => line[..line.IndexOf('=')], line => line[(line.IndexOf('=') + 1)..]);

    [Fact]
    public void TheStepRunsAfterTheHardenedComposeAndBeforePublishAndNotAfterTheEnvMetadataStep()
    {
        var step = HomeAssistantApp.Step(_ => Task.CompletedTask);

        step.Name.Should().Be("home-assistant-app");
        step.DependsOnSteps.Should().BeEquivalentTo("harden-main-compose");
        step.RequiredBySteps.Should().BeEquivalentTo(WellKnownPipelineSteps.Publish);
    }

    [Fact]
    public void TheAppKnowsTheMigrationAndTheReleaseOfTheBaseline()
        => Render()["baseline"].Should().Be("20270101000000_LastOfTheRelease v0.5.0\n");

    [Theory]
    [InlineData("v0.4.1", "${BUILD_FROM}")]
    [InlineData("v0.5.0", "ghcr.io/nightscout/nocturne/nocturne-home-assistant-${BUILD_ARCH}:0.5.0")]
    [InlineData("v0.10.0", "ghcr.io/nightscout/nocturne/nocturne-home-assistant-${BUILD_ARCH}:0.10.0")]
    public void TheAppCarriesTheBaselinesReleaseOnceThatReleaseHadAnApp(string release, string image)
        => HomeAssistantApp.Placeholders(Web, Baseline with { Release = release })["BASELINE_APP"].Should().Be(image);

    [Theory]
    [InlineData("[MigrationBaseline(\"main\")]", "[Migration(\"20270101000000_Last\")]")]
    [InlineData("[MigrationBaseline(\"v0.5.0\")]", "")]
    public void ABaselineWithoutItsReleaseOrIdFailsThePublish(string source, string designer)
    {
        var parse = () => MigrationBaseline.Parse(source, designer);

        parse.Should().Throw<InvalidOperationException>().WithMessage("*baseline migration*");
    }

    [Fact]
    public void WhatTheInitScriptFillsStaysAPlaceholder()
    {
        var api = Env(Render()["api.env"]);

        api["INSTANCE_KEY"].Should().Be("${INSTANCE_KEY}");
        api["BASE_DOMAIN"].Should().Be("${BASE_DOMAIN}");
    }

    [Fact]
    public void ASettingWithAPublishedDefaultTakesIt()
    {
        Env(Render()["api.env"])["Telemetry__PageCounts__Enabled"].Should().BeEmpty();
        Env(Render()["postgres.env"])["POSTGRES_USER"].Should().Be("nocturne");
    }

    [Fact]
    public void TheAppReportsHomeAssistantAsItsInstallType()
        => Env(Render()["api.env"])["NOCTURNE_INSTALL_TYPE"].Should().Be("home-assistant");

    [Fact]
    public void AFeatureTheAppDoesNotOfferRunsEmpty()
    {
        Env(Render()["web.env"])["DISCORD_BOT_TOKEN"].Should().BeEmpty();
    }

    [Fact]
    public void ASecretOfAFeatureTheAppDoesNotOfferIsNeitherGeneratedNorFilled()
    {
        var files = Render();

        files["secrets"].Should().Be("INSTANCE_KEY\nPOSTGRES_APP_PASSWORD\nPOSTGRES_PASSWORD\n");
        files["variables"].Should().NotContain("WATCHTOWER_API_TOKEN");
        Env(files["api.env"])["ReleaseCheck__Watchtower__Token"].Should().BeEmpty();
    }

    [Fact]
    public void AServiceTheAppDoesNotRunFailsThePublish()
    {
        var compose = Compose + "\n  nocturne-worker:\n    image: \"worker\"\n";

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*nocturne-worker service, which the app does not run*");
    }

    [Fact]
    public void ServicesTheAppReplacesAreLeftOut()
    {
        var compose = Compose + "\n  watchtower:\n    image: \"watchtower\"\n    volumes: [\"/var/run/docker.sock:/var/run/docker.sock\"]\n";

        var render = () => Render(compose);

        render.Should().NotThrow();
    }

    [Fact]
    public void ASettingOfAServiceTheAppDoesNotReproduceFailsThePublish()
    {
        var compose = Compose.Replace(
            "  nocturne-web:\n    environment:",
            "  nocturne-web:\n    volumes: [\"uploads:/app/uploads\"]\n    environment:");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*nocturne-web sets volumes*does not reproduce*");
    }

    [Fact]
    public void TheApiReadsTheFreeSpaceOfTheAppsOwnVolume()
    {
        var compose = Compose
            .Replace("      HTTP_PORTS: \"8080\"\n", "      HTTP_PORTS: \"8080\"\n      DbSize__DataPath: \"/var/lib/nocturne-disk-probe\"\n")
            .Replace("  nocturne-api:\n    environment:", "  nocturne-api:\n    volumes: [{ type: volume, source: nocturne-disk-probe, target: /var/lib/nocturne-disk-probe }]\n    environment:");
        compose.Should().Contain("DbSize__DataPath").And.Contain("source: nocturne-disk-probe");

        Env(Render(compose)["api.env"])["DbSize__DataPath"].Should().Be("/data");
        Env(Render()["api.env"])["DbSize__DataPath"].Should().Be("/data", "the app always knows its volume");
    }

    [Theory]
    [InlineData("{ type: volume, source: uploads, target: /app/uploads }")]
    [InlineData("\"uploads:/app/uploads\"")]
    public void AnyOtherVolumeOfTheApiFailsThePublish(string volume)
    {
        var compose = Compose.Replace("  nocturne-api:\n    environment:", $"  nocturne-api:\n    volumes: [{volume}]\n    environment:");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*nocturne-api mounts*/app/uploads*does not reproduce*");
    }

    [Fact]
    public void AUrlOfAServiceWithoutAPortFailsThePublish()
    {
        var compose = Compose.Replace("\"http://nocturne-web:8000\"", "\"http://nocturne-web\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*WEB_URL to a URL of nocturne-web without a port*");
    }

    [Fact]
    public void AnExactRouteKeepsTheBarePrefixACatchAllAlsoMatches()
    {
        var compose = Compose
            .Replace(
                "      REVERSEPROXY__ROUTES__route3__MATCH__PATH: \"/pebble\"",
                "      REVERSEPROXY__ROUTES__route3__MATCH__PATH: \"/pebble\"\n      REVERSEPROXY__ROUTES__route5__MATCH__PATH: \"/pebble/{**rest}\"\n      REVERSEPROXY__ROUTES__route5__CLUSTERID: \"cluster_nocturne-web\"");

        var routes = Render(compose)["routes.caddy"];

        Regex.Matches(routes, @"handle /pebble \{").Should().HaveCount(1);
        routes.Should().MatchRegex(@"handle /pebble \{\s*import to_nocturne_api");
        routes.Should().MatchRegex(@"handle /pebble/\* \{\s*import to_nocturne_web");
    }

    [Fact]
    public void ASettingNobodyDecidedForTheAppFailsThePublish()
    {
        var compose = Compose.Replace("\"${DISCORD_BOT_TOKEN:-}\"", "\"${SOMETHING_NEW:-}\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*${SOMETHING_NEW}*does not decide*");
    }

    [Fact]
    public void AnInterpolationTheInitScriptCannotFillFailsThePublish()
    {
        var compose = Compose.Replace("\"${DISCORD_BOT_TOKEN:-}\"", "\"${DISCORD_BOT_TOKEN:?required}\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*init script cannot fill*");
    }

    [Fact]
    public void AFeatureTheAppDoesNotOfferRunsWithItsComposeFallback()
    {
        var compose = Compose.Replace("\"${DISCORD_BOT_TOKEN:-}\"", "\"${DISCORD_BOT_TOKEN:-off}\"");

        Env(Render(compose)["web.env"])["DISCORD_BOT_TOKEN"].Should().Be("off");
    }

    [Fact]
    public void AFallbackTheInitScriptWouldHaveToApplyFailsThePublish()
    {
        var compose = Compose.Replace("\"${BASE_DOMAIN}\"", "\"${BASE_DOMAIN:-nocturne.local}\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*BASE_DOMAIN*fallback the app's init script cannot apply*");
    }

    [Fact]
    public void AnEmptyFallbackOfWhatTheInitScriptFillsStaysAPlaceholder()
    {
        var compose = Compose.Replace("\"${BASE_DOMAIN}\"", "\"${BASE_DOMAIN:-}\"");

        Env(Render(compose)["api.env"])["BASE_DOMAIN"].Should().Be("${BASE_DOMAIN}");
    }

    [Fact]
    public void ServicesReachEachOtherOnLoopback()
    {
        var files = Render();
        var api = Env(files["api.env"]);
        var web = Env(files["web.env"]);

        api["ConnectionStrings__nocturne-postgres"].Should().Be("Host=127.0.0.1;Port=5432;Password=${POSTGRES_APP_PASSWORD}");
        api["WEB_URL"].Should().Be("http://127.0.0.1:5173");
        web["NOCTURNE_API_URL"].Should().Be("http://127.0.0.1:5080");
    }

    [Fact]
    public void TheApiAndTheWebAppListenOnLoopbackOnly()
    {
        var files = Render();
        var api = Env(files["api.env"]);
        var web = Env(files["web.env"]);

        api.Should().NotContainKey("HTTP_PORTS");
        api["ASPNETCORE_URLS"].Should().Be("http://127.0.0.1:5080");
        web["PORT"].Should().Be("5173");
        web["HOST"].Should().Be("127.0.0.1");
    }

    [Fact]
    public void AServiceOnAPortTheAppDoesNotKnowFailsThePublish()
    {
        var compose = Compose.Replace("\"http://nocturne-api:8080\"\n      DISCORD", "\"http://nocturne-api:9090\"\n      DISCORD");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*port 9090*");
    }

    [Fact]
    public void AnAddressOfAServiceTheAppDoesNotRunFailsThePublish()
    {
        var compose = Compose.Replace("\"http://nocturne-web:8000\"", "\"http://gateway:5000\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*gateway, which the app does not run*");
    }

    [Fact]
    public void AServiceThatMovedPortIsReachedWhereTheAppRunsIt()
    {
        var compose = Compose.Replace("8000", "8001");

        Env(Render(compose)["api.env"])["WEB_URL"].Should().Be("http://127.0.0.1:5173");
    }

    [Fact]
    public void AnAddressOnAPortTheServiceDoesNotExposeFailsThePublish()
    {
        var compose = Compose.Replace("expose: [\"8000\"]", "expose: [\"8001\"]");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*nocturne-web on port 8000, where the app only knows port 8001*");
    }

    [Fact]
    public void AServiceThatExposesTwoPortsFailsThePublish()
    {
        var compose = Compose.Replace("expose: [\"8000\"]", "expose: [\"8000\", \"9000\"]");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*nocturne-web exposes [8000, 9000]*one port*");
    }

    [Fact]
    public void TheWebAppGetsTheEnvironmentOfItsImage()
    {
        Env(Render()["web.env"])["NODE_ENV"].Should().Be("production");
    }

    [Fact]
    public void TheComposeEnvironmentWinsOverTheImagesAsInDocker()
    {
        var compose = Compose.Replace("PORT: \"8000\"", "PORT: \"8000\"\n      BODY_SIZE_LIMIT: \"1M\"");

        Env(Render(compose)["web.env"])["BODY_SIZE_LIMIT"].Should().Be("1M");
    }

    private const string DependenciesStage = """
        FROM node:24-alpine AS dependencies
        RUN npm install -g pnpm@11.5.0
        RUN pnpm install --prod --frozen-lockfile --filter @nocturne/app...

        """;

    [Fact]
    public void TheWebImageIsReadFromItsRuntimeStage()
    {
        var web = WebImage.Read("""
            FROM --platform=$BUILDPLATFORM node:24-alpine AS builder
            ENV NODE_OPTIONS=--max-old-space-size=8192
            RUN npm install -g pnpm@10.0.0
            RUN node -e "build"
            FROM node:24-alpine AS dependencies
            RUN npm install -g pnpm@11.5.0
            RUN pnpm install --prod --frozen-lockfile --filter @nocturne/app...
            FROM node:22-alpine
            RUN node -e "import('zod'); \
              import('x')"
            env NODE_ENV=production
            ENV PORT=5173
            """);

        web.NodeMajor.Should().Be("22");
        web.Environment.Should().BeEquivalentTo(new Dictionary<string, string> { ["NODE_ENV"] = "production" });
        web.ImportCheck.Should().Be("RUN node -e \"import('zod');   import('x')\"", "Docker joins a continued line to the next");
        web.PnpmVersion.Should().Be("11.5.0", "the app installs the production dependencies with the pnpm that installed them, not the builder's");
    }

    [Fact]
    public void TheWebImageIsReadAsDockerReadsItsLines()
    {
        var web = WebImage.Read(
            DependenciesStage
            + "FROM node:24\n"
            + "# a comment that ends in a backslash \\\n"
            + "ENV A=1\n"
            + "\tenv B=2\n"
            + "RUN  node -e \"import('a'); \\  \t\n"
            + "# a comment inside the instruction\n"
            + "import('b')\"\n");

        web.Environment.Should().BeEquivalentTo(new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" });
        web.ImportCheck.Should().Be("RUN  node -e \"import('a'); import('b')\"");
    }

    [Theory]
    [InlineData("FROM node:24\nENV A=1 B=2\nRUN node -e \"x\"\n", "*ENV A=1 B=2*")]
    [InlineData("FROM node:24\nENV A=\"x\"\nRUN node -e \"x\"\n", "*ENV A=\"x\"*")]
    [InlineData("FROM node:24\nENV A=$B\nRUN node -e \"x\"\n", "*ENV A=$B*")]
    [InlineData("FROM node:24\nENV A=1\n", "*0 import checks*")]
    [InlineData("FROM alpine\nRUN node -e \"x\"\n", "*node:<major>*")]
    public void AWebImageTheAppCannotFollowFailsThePublish(string dockerfile, string message)
    {
        var read = () => WebImage.Read(dockerfile);

        read.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    private const string Runtime = "FROM node:24\nRUN node -e \"x\"\n";

    [Theory]
    [InlineData("FROM node:24 AS a\nRUN npm install -g pnpm@11.5.0\n" + Runtime, "*has 0 stages that install*")]
    [InlineData(
        "FROM node:24 AS a\nRUN npm install -g pnpm@11.5.0\nRUN pnpm install --prod\n"
        + "FROM node:24 AS b\nRUN npm install -g pnpm@11.5.0\nRUN pnpm install --frozen-lockfile --prod\n" + Runtime,
        "*has 2 stages that install*")]
    [InlineData("FROM node:24 AS a\nRUN pnpm install --prod\n" + Runtime, "*has 0 RUN npm install -g pnpm@<version> lines*")]
    [InlineData(
        "FROM node:24 AS a\nRUN npm install -g pnpm@11.5.0\nRUN npm install -g pnpm@11.6.0\nRUN pnpm install --prod\n" + Runtime,
        "*has 2 RUN npm install -g pnpm@<version> lines*")]
    [InlineData("FROM node:24 AS a\nRUN npm install -g pnpm@latest\nRUN pnpm install --prod\n" + Runtime, "*has 0 RUN npm install -g pnpm@<version> lines*")]
    public void AWebImageWithoutOnePnpmForItsProductionDependenciesFailsThePublish(string dockerfile, string message)
    {
        var read = () => WebImage.Read(dockerfile);

        read.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void TheAppIsGivenThePnpmOfTheWebImage()
        => HomeAssistantApp.Placeholders(Web, Baseline)["WEB_PNPM_VERSION"].Should().Be("11.5.0");

    [Fact]
    public void ADevelopmentInstallIsNotTheProductionOne()
    {
        var web = WebImage.Read(
            "FROM node:24 AS builder\nRUN npm install -g pnpm@10.0.0\nRUN pnpm install --frozen-lockfile --production-ish\n"
            + DependenciesStage + Runtime);

        web.PnpmVersion.Should().Be("11.5.0");
    }

    [Fact]
    public void RoutesAreMatchedMostSpecificFirstAndEndWithTheWebApp()
    {
        var routes = Render()["routes.caddy"];

        var handles = Regex.Matches(routes, @"handle( [^{]*)? \{\s*import (\w+)")
            .Select(match => $"{match.Groups[1].Value.Trim()} -> {match.Groups[2].Value}")
            .ToList();

        handles.Should().Equal(
            "/api/oauth -> to_nocturne_api",
            "/api/oauth/* -> to_nocturne_api",
            "@route_0 -> to_nocturne_api_Instance_Key_Instance_Service_Nocturne_Client_Ip_Nocturne_Client_Ip_Signature",
            "/pebble -> to_nocturne_api",
            "/api -> to_nocturne_web",
            "/api/* -> to_nocturne_web",
            " -> to_nocturne_web");
        handles.Should().OnlyContain(handle => !handle.Split(" -> ")[0].Contains(' '),
            "Caddy refuses a handle with more than one path matcher");
        routes.Should().Contain("reverse_proxy 127.0.0.1:5080 {");
        routes.Should().Contain("header_up X-Forwarded-For {http.request.client_ip}");
    }

    [Fact]
    public void ARouteTransformCaddyWouldNotReproduceFailsThePublish()
    {
        var compose = Compose.Replace(
            "TRANSFORMS__1__RequestHeaderOriginalHost: \"True\"",
            "TRANSFORMS__1__PathRemovePrefix: \"/api\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*route0 has transforms*");
    }

    [Fact]
    public void CookieFreeLegacyRoutesKeepTheirMatcherAndEveryHeaderRemoval()
    {
        var caddy = Render()["routes.caddy"];

        caddy.Should().Contain("path /api/v1 /api/v1/*\n\t\t\tnot header Cookie *\n\t\t\tnot path_regexp traversal");
        caddy.Should().Contain("header_up -X-Instance-Key");
        caddy.Should().Contain("header_up -X-Instance-Service");
        caddy.Should().Contain("header_up -X-Nocturne-Client-Ip");
        caddy.Should().Contain("header_up -X-Nocturne-Client-Ip-Signature");
        caddy.IndexOf("handle @route_", StringComparison.Ordinal).Should().BeLessThan(
            caddy.IndexOf("handle /api/*", StringComparison.Ordinal));
        caddy.Should().Contain("handle /api/*", "the cookie-bearing request still falls through to the web route");
    }

    [Fact]
    public void AnUnknownHeaderMatchFailsThePublish()
    {
        var compose = Compose.Replace(
            "REVERSEPROXY__ROUTES__route4__MATCH__HEADERS__0__NAME: \"Cookie\"",
            "REVERSEPROXY__ROUTES__route4__MATCH__HEADERS__0__NAME: \"Authorization\"",
            StringComparison.Ordinal);

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*header match*");
    }

    [Fact]
    public void ARouteMatchOnMoreThanThePathFailsThePublish()
    {
        var compose = Compose.Replace(
            "REVERSEPROXY__ROUTES__route3__CLUSTERID",
            "REVERSEPROXY__ROUTES__route3__MATCH__HOSTS__0: \"a.example\"\n      REVERSEPROXY__ROUTES__route3__CLUSTERID");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*MATCH__HOSTS__0*");
    }

    [Fact]
    public void ARoutePatternWithParametersFailsThePublish()
    {
        var compose = Compose.Replace("\"/pebble\"", "\"/pebble/{id}\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*/pebble/{id}*literal paths*");
    }

    [Fact]
    public void AGatewayWithoutARouteForEveryOtherPathFailsThePublish()
    {
        var compose = Compose.Replace("\"/{**catchall}\"", "\"/other\"");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*no route for every other path*");
    }

    [Fact]
    public void PostgresGetsTheComposeCommandLine()
    {
        Render()["postgres.args"].Should().Be("-c\nmax_connections=130\n");
    }

    [Fact]
    public void APostgresCommandThatIsNotSettingsFailsThePublish()
    {
        var compose = Compose.Replace("[\"-c\", \"max_connections=130\"]", "[\"postgres\", \"-c\", \"max_connections=130\"]");

        var render = () => Render(compose);

        render.Should().Throw<InvalidOperationException>().WithMessage("*-c name=value*");
    }

    [Fact]
    public void TheOnDemandTlsCheckAsksTheApiOnLoopback()
    {
        Render()["tls-ask.caddy"].Should().EndWith("ask http://127.0.0.1:5080/api/v4/platform/tls-authorize\n");
    }

    [Fact]
    public void ACaddyfileWithoutTheOnDemandTlsCheckFailsThePublish()
    {
        var render = () => Render(caddyfile: "{\n}\n");

        render.Should().Throw<InvalidOperationException>().WithMessage("*no on_demand_tls ask*");
    }
}

/// <summary>
/// The hand-written parts of the app in <c>src/Aspire/Nocturne.Aspire.Host/home-assistant</c> agree
/// with each other and with what they stand in for.
/// </summary>
[Trait("Category", "Guard")]
public class HomeAssistantAppSourceTests
{
    private static readonly string App = Path.Combine(
        RepoTree.Root, "src", "Aspire", "Nocturne.Aspire.Host", "home-assistant", "nocturne");

    private static IReadOnlyDictionary<string, string> Placeholders
        => HomeAssistantApp.Placeholders(
            WebImage.Read(File.ReadAllText(Path.Combine(RepoTree.Root, "Dockerfile.web"))),
            MigrationBaseline.Read(Path.Combine(RepoTree.Root, MigrationBaseline.Directory)));

    /// <summary>The file as the publisher writes it: a <c>@@NAME@@</c> cannot start a YAML scalar.</summary>
    private static YamlMappingNode Yaml(string relative)
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(PublishedStack.Fill(File.ReadAllText(Path.Combine(App, relative)), Placeholders, relative));
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    private static IEnumerable<string> Keys(YamlNode node)
        => ((YamlMappingNode)node).Children.Keys.Select(key => ((YamlScalarNode)key).Value!);

    private static string InitScript
        => File.ReadAllText(Path.Combine(App, "rootfs", "etc", "s6-overlay", "scripts", "init-nocturne"));

    [Fact]
    public void EveryOptionHasATranslationAndNoTranslationIsLeftOver()
    {
        var config = Yaml("config.yaml");
        var translations = Yaml(Path.Combine("translations", "en.yaml"));

        Keys(translations["configuration"]).Should().BeEquivalentTo(Keys(config["schema"]));
        Keys(translations["network"]).Should().BeEquivalentTo(Keys(config["ports"]));
        Keys(config["ports_description"]).Should().BeEquivalentTo(Keys(config["ports"]));
    }

    [Fact]
    public void TheInitScriptReadsEveryOption()
    {
        var script = InitScript;

        foreach (var option in Keys(Yaml("config.yaml")["schema"]))
            script.Should().Contain($"option {option})", $"the app offers {option}");
    }

    [Fact]
    public void TheHttpsChoicesAreTheOnesTheEdgeServes()
    {
        var schema = ((YamlScalarNode)Yaml("config.yaml")["schema"]["https"]).Value!;
        var choices = Regex.Match(schema, @"^list\((?<choices>.+)\)$").Groups["choices"].Value.Split('|');
        var served = Directory.GetFiles(Path.Combine(App, "rootfs", "etc", "nocturne", "https"), "*.caddy")
            .Select(Path.GetFileNameWithoutExtension);

        served.Should().BeEquivalentTo(choices);
        InitScript.Should().Contain(string.Join(" | ", choices));
    }

    private static IEnumerable<string> TextFiles
        => RepoTree.EnumerateFiles(App).Where(file => Path.GetExtension(file) != ".png");

    [Fact]
    public void ThePostgresMajorVersionComesFromTheAppHost()
    {
        var literal = TextFiles
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"postgresql[/-]\d|PG_MAJOR=\d|pg_dropcluster --stop \d"))
            .Select(file => Path.GetRelativePath(App, file));

        literal.Should().BeEmpty("a database directory opens only with the major version that made it, which is the compose bundle's");
    }

    [Fact]
    public void TheAppInstallsTheWebImagesPnpmAndNoOther()
    {
        var dockerfile = File.ReadAllText(Path.Combine(App, "Dockerfile"));

        Regex.Matches(dockerfile, @"pnpm@\S+").Select(match => match.Value)
            .Should().Equal(["pnpm@@@WEB_PNPM_VERSION@@"], "the lockfile is read with the pnpm Dockerfile.web installs it with");
        Placeholders["WEB_PNPM_VERSION"].Should().MatchRegex(@"^\d+\.\d+\.\d+$");
    }

    public static TheoryData<string> AppDockerfiles => new(
        Path.Combine("src", "Aspire", "Nocturne.Aspire.Host", "home-assistant", "nocturne", "Dockerfile"),
        Path.Combine("deploy", "home-assistant", "nocturne", "Dockerfile"));

    [Theory]
    [MemberData(nameof(AppDockerfiles))]
    public void TheAppImageTakesNodeAndNoPackageManager(string file)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoTree.Root, file)).Select(line => line.Trim()).ToList();
        var finalStage = lines.Skip(lines.FindLastIndex(line => line.StartsWith("FROM ", StringComparison.Ordinal)) + 1);

        var sources = finalStage
            .Where(line => line.StartsWith("COPY ", StringComparison.Ordinal))
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Where(token => !token.StartsWith("--", StringComparison.Ordinal)).ToList())
            .SelectMany(tokens => tokens.SkipLast(1))
            .ToList();

        sources.Should().Contain("/usr/local/bin/node");
        sources.Where(source => source.StartsWith("/usr/local/lib/node_modules", StringComparison.Ordinal)
                || (source.StartsWith("/usr/local/bin/", StringComparison.Ordinal) && source != "/usr/local/bin/node"))
            .Should().BeEmpty($"{file} installs pnpm only in its build stage, and the app runs node alone");
    }

    [Fact]
    public void APlaceholderWithoutAValueFailsThePublish()
    {
        var fill = () => PublishedStack.Fill("a @@NOT_A_FACT@@ b", Placeholders, "file");

        fill.Should().Throw<InvalidOperationException>().WithMessage("*file holds @@NOT_A_FACT@@*");
    }

    [Fact]
    public void ThePublisherFillsEveryPlaceholderOfTheApp()
    {
        var placeholders = Placeholders;

        foreach (var file in TextFiles)
        {
            var fill = () => PublishedStack.Fill(File.ReadAllText(file), placeholders, file);
            fill.Should().NotThrow();
        }
    }

    [Fact]
    public void HomeAssistantWaitsForTheApiToShutDownBeforeKillingIt()
    {
        var timeout = int.Parse(((YamlScalarNode)Yaml("config.yaml")["timeout"]).Value!, System.Globalization.CultureInfo.InvariantCulture);

        timeout.Should().BeGreaterThan(
            ApplicationConstants.Shutdown.HostTimeoutSeconds + ApplicationConstants.Shutdown.ContainerMarginSeconds,
            "s6 stops the API before Postgres, and Postgres needs its own time after");
    }

    [Fact]
    public void TheRequiredOptionHasNoDefault()
    {
        var config = Yaml("config.yaml");

        Keys(config["options"]).Should().NotContain("domain", "Home Assistant starts no app whose required option is unset");
        Keys(config["schema"]).Should().Contain("domain");
    }
}
