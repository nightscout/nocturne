#pragma warning disable ASPIREPIPELINES001
#pragma warning disable ASPIREPIPELINES004

using System.Text;
using System.Text.RegularExpressions;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Publishing;

public static class HomeAssistantAppPublisherExtensions
{
    /// <summary>
    /// Registers a publish pipeline step that emits <c>home-assistant/</c>, a Home Assistant app
    /// repository whose one app runs the whole stack in a single container. The hand-written
    /// parts come from the AppHost's <c>home-assistant</c> directory, with each <c>@@NAME@@</c>
    /// filled from <see cref="PublishedStack"/> and <c>Dockerfile.web</c>; what each process is
    /// started with comes from the published compose (see <see cref="HomeAssistantApp"/>).
    /// </summary>
    public static IDistributedApplicationBuilder AddHomeAssistantAppPublisher(
        this IDistributedApplicationBuilder builder)
    {
        var sourceDirectory = Path.Combine(builder.AppHostDirectory, "home-assistant");
        var solutionRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", ".."));
        var initScriptPath = Path.Combine(solutionRoot, "docs", "postgres", "container-init", "00-init.sh");
        var caddyfilePath = Path.Combine(builder.AppHostDirectory, "caddy", "Caddyfile");
        var webDockerfilePath = Path.Combine(solutionRoot, "Dockerfile.web");
        var migrationsDirectory = Path.Combine(solutionRoot, MigrationBaseline.Directory);

        builder.Pipeline.AddStep(HomeAssistantApp.Step(
            async ctx =>
            {
                var outputPath = ctx.Services.GetRequiredService<IPipelineOutputService>().GetOutputDirectory();
                var webImage = WebImage.Read(await File.ReadAllTextAsync(webDockerfilePath, ctx.CancellationToken));

                var baseline = MigrationBaseline.Read(migrationsDirectory);

                var rendered = HomeAssistantApp.Render(
                    await File.ReadAllTextAsync(Path.Combine(outputPath, "docker-compose.yaml"), ctx.CancellationToken),
                    await HomeAssistantApp.DefaultsAsync(ctx.Model.Resources, ctx.CancellationToken),
                    InstallScripts.GeneratedSecrets(ctx.Model),
                    await File.ReadAllTextAsync(caddyfilePath, ctx.CancellationToken),
                    webImage,
                    baseline);

                var target = Path.Combine(outputPath, HomeAssistantApp.DirectoryName);
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                CopyTree(sourceDirectory, target, HomeAssistantApp.Placeholders(webImage, baseline));

                var generated = Path.Combine(target, HomeAssistantApp.GeneratedDirectory);
                Directory.CreateDirectory(generated);
                foreach (var (name, content) in rendered.Files)
                    await File.WriteAllTextAsync(Path.Combine(generated, name), content, ctx.CancellationToken);
                await File.WriteAllTextAsync(
                    Path.Combine(generated, HomeAssistantApp.PostgresInitName),
                    (await File.ReadAllTextAsync(initScriptPath, ctx.CancellationToken)).ReplaceLineEndings("\n"),
                    ctx.CancellationToken);

                ctx.Logger.LogInformation("[home-assistant-app] Wrote {Directory}/", HomeAssistantApp.DirectoryName);
            }));

        return builder;
    }

    private static void CopyTree(string source, string target, IReadOnlyDictionary<string, string> placeholders)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // Text keeps LF whatever the checkout did to it: these files are read inside a Linux image.
            if (Path.GetExtension(file) is ".png")
                File.Copy(file, destination);
            else
                File.WriteAllText(destination, PublishedStack.Fill(File.ReadAllText(file).ReplaceLineEndings("\n"), placeholders, relative));
        }
    }
}

internal sealed record RenderedHomeAssistantApp(IReadOnlyDictionary<string, string> Files);

/// <summary>
/// The migration the database baseline is and the release it squashes up to, the oldest one this
/// build upgrades from (see <c>scripts/squash-migrations.cs</c>), read from the migrations' source.
/// </summary>
internal sealed partial record MigrationBaseline(string MigrationId, string Release)
{
    public static readonly string Directory = Path.Combine(
        "src", "Infrastructure", "Nocturne.Infrastructure.Data.Migrations", "Migrations");

    [GeneratedRegex(@"\[MigrationBaseline\(""(?<release>v\d+\.\d+\.\d+)""\)\]", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseAttribute();

    [GeneratedRegex(@"\[Migration\(""(?<id>\w+)""\)\]", RegexOptions.CultureInvariant)]
    private static partial Regex IdAttribute();

    public static MigrationBaseline Read(string migrationsDirectory)
    {
        var sources = System.IO.Directory.GetFiles(migrationsDirectory, "*_Baseline.cs");
        if (sources is not [var source])
            throw new InvalidOperationException($"[home-assistant-app] {migrationsDirectory} has {sources.Length} baselines; it has exactly one.");
        return Parse(File.ReadAllText(source), File.ReadAllText(Path.ChangeExtension(source, ".Designer.cs")));
    }

    public static MigrationBaseline Parse(string source, string designer)
    {
        var release = ReleaseAttribute().Match(source);
        var id = IdAttribute().Match(designer);
        return release.Success && id.Success
            ? new MigrationBaseline(id.Groups["id"].Value, release.Groups["release"].Value)
            : throw new InvalidOperationException("[home-assistant-app] The baseline migration does not name its release (vX.Y.Z) and its id.");
    }
}

/// <summary>
/// What the runtime stage of <c>Dockerfile.web</c> gives the web app, which the app's one image
/// has to give it too: the major version of Node, the environment other than PORT, which the app
/// chooses, and the import check its build runs. The app installs the production dependencies
/// again, for glibc, with the pnpm of the stage that installs them for the image.
/// </summary>
internal sealed partial record WebImage(
    string NodeMajor,
    IReadOnlyDictionary<string, string> Environment,
    string ImportCheck,
    string PnpmVersion)
{
    [GeneratedRegex(@"^FROM\s+(--platform=\S+\s+)?(docker\.io/library/)?node:(?<major>\d+)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NodeStage();

    // A value the shell would change (quotes, $, a backslash) is refused, since the app's run
    // script passes it on as written.
    [GeneratedRegex(@"^ENV\s+(?<name>[A-Z_][A-Z0-9_]*)=(?<value>[^\s""'$\\]+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EnvLine();

    [GeneratedRegex(@"^ENV\s", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EnvInstruction();

    [GeneratedRegex(@"^RUN\s+node\s+-e\s", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ImportCheckInstruction();

    [GeneratedRegex(@"^RUN\s+pnpm\s+install\s(.*\s)?--prod(\s|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProductionInstall();

    [GeneratedRegex(@"^RUN\s+npm\s+install\s+-g\s+pnpm@(?<version>\d[\w.+-]*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PnpmInstall();

    public static WebImage Read(string dockerfile)
    {
        var instructions = Instructions(dockerfile);
        var from = instructions.FindLastIndex(line => line.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase));
        if (from < 0)
            throw new InvalidOperationException("[home-assistant-app] Dockerfile.web has no FROM.");

        var node = NodeStage().Match(instructions[from]);
        if (!node.Success)
            throw new InvalidOperationException(
                $"[home-assistant-app] Dockerfile.web's runtime stage is \"{instructions[from]}\"; the app takes its Node version from a node:<major> image.");

        var stage = instructions[(from + 1)..];
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in stage.Where(line => EnvInstruction().IsMatch(line)))
        {
            var match = EnvLine().Match(line);
            if (!match.Success)
                throw new InvalidOperationException(
                    $"[home-assistant-app] Dockerfile.web sets \"{line}\" in its runtime stage; the app reads only ENV NAME=value lines whose value has no space, quote, $ or backslash.");
            if (match.Groups["name"].Value != "PORT")
                environment[match.Groups["name"].Value] = match.Groups["value"].Value;
        }

        var checks = stage.Where(line => ImportCheckInstruction().IsMatch(line)).ToList();
        if (checks.Count != 1)
            throw new InvalidOperationException(
                $"[home-assistant-app] Dockerfile.web's runtime stage has {checks.Count} import checks (RUN node -e lines); the app runs exactly one.");

        return new WebImage(node.Groups["major"].Value, environment, checks[0], PnpmOf(instructions));
    }

    private static string PnpmOf(List<string> instructions)
    {
        var starts = instructions
            .Select((line, index) => (line, index))
            .Where(instruction => instruction.line.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase))
            .Select(instruction => instruction.index)
            .Append(instructions.Count)
            .ToList();
        var installing = starts.Zip(starts.Skip(1), (start, end) => instructions[(start + 1)..end])
            .Where(stage => stage.Any(line => ProductionInstall().IsMatch(line)))
            .ToList();
        if (installing.Count != 1)
            throw new InvalidOperationException(
                $"[home-assistant-app] Dockerfile.web has {installing.Count} stages that install the production dependencies (RUN pnpm install --prod); the app installs them again with the pnpm of exactly one.");

        var pnpm = installing[0].Select(line => PnpmInstall().Match(line)).Where(match => match.Success).ToList();
        if (pnpm.Count != 1)
            throw new InvalidOperationException(
                $"[home-assistant-app] The Dockerfile.web stage that installs the production dependencies has {pnpm.Count} RUN npm install -g pnpm@<version> lines; the app installs exactly that one.");

        return pnpm[0].Groups["version"].Value;
    }

    /// <summary>
    /// One line per instruction, as Docker reads them: a backslash at the end of a line, blanks
    /// after it allowed, continues the instruction, and a comment line inside one is dropped. A
    /// comment line is never continued.
    /// </summary>
    private static List<string> Instructions(string dockerfile)
    {
        var instructions = new List<string>();
        var current = new StringBuilder();
        var continued = false;
        foreach (var line in dockerfile.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith('#'))
            {
                if (!continued)
                    instructions.Add("");
                continue;
            }

            var end = line.TrimEnd(' ', '\t');
            continued = end.EndsWith('\\');
            current.Append(continued ? end[..^1] : line);
            if (!continued)
            {
                instructions.Add(current.ToString().Trim());
                current.Clear();
            }
        }
        if (current.Length > 0)
            instructions.Add(current.ToString().Trim());
        return instructions;
    }
}

/// <summary>
/// Turns the published compose into what the app's single container starts its processes with.
/// The compose stays the one description of the stack: each service's environment, the gateway's
/// routes, Postgres's arguments and bootstrap settings, and the secrets to generate are read from
/// it, so a setting added there reaches the app or fails the publish.
/// </summary>
/// <remarks>
/// Inside the container the services reach each other on loopback, and Caddy takes the gateway's
/// place: it is the only hop that sees the client, so it routes as the gateway would. Every
/// <c>${NAME}</c> a service's environment uses is decided here: filled by the app's init script
/// (a generated secret or an option), resolved to its published default, or listed in
/// <see cref="Unset"/> as a feature the app does not offer. Any other name fails the publish.
/// </remarks>
internal static class HomeAssistantApp
{
    public const string DirectoryName = "home-assistant";
    public const string GeneratedDirectory = "nocturne/rootfs/usr/share/nocturne";
    public const string PostgresInitName = "postgres-init.sh";

    private const string Loopback = "127.0.0.1";

    /// <summary>The app's one volume, which holds the database.</summary>
    private const string Data = "/data";
    private const string Api = "nocturne-api";
    private const string Web = "nocturne-web";
    private const string Postgres = "nocturne-postgres-server";
    private const string Gateway = "gateway";

    /// <summary>The app was first published after this release, so an earlier baseline has no app to carry.</summary>
    private static readonly Version LastReleaseWithoutTheApp = new(0, 4, 1);

    private const string GeneratedNotice =
        "# GENERATED by scripts/publish-release.cs from the Aspire AppHost. Do not edit this copy by hand.\n";

    /// <summary>Where each service listens in the app. Where it listens in the compose is its one <c>expose</c>.</summary>
    private static readonly Dictionary<string, int> AppPorts = new()
    {
        [Api] = 5080,
        [Web] = 5173,
        [Postgres] = 5432,
    };

    /// <summary>
    /// The keys of each compose service the app reads or reproduces otherwise: the Postgres data
    /// volume is <c>/data/postgres</c>, the API's disk probe is <see cref="Data"/>, and the init script config is
    /// <see cref="PostgresInitName"/>.
    /// A key outside these (a new volume, a command, an env_file) is something the app would drop.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> ReadKeys = new()
    {
        [Api] = ["environment", "expose", "volumes"],
        [Web] = ["environment", "expose"],
        [Postgres] = ["environment", "expose", "command", "configs", "volumes"],
        [Gateway] = ["environment", "expose", "command", "entrypoint"],
    };

    /// <summary>Keys about the container itself, which s6 and the app's one image take the place of.</summary>
    private static readonly HashSet<string> ContainerKeys =
        ["depends_on", "healthcheck", "image", "labels", "logging", "networks", "restart", "stop_grace_period"];

    /// <summary>Services whose work the app does another way: Caddy is the edge, and Home Assistant updates the app.</summary>
    private static readonly HashSet<string> ReplacedServices = ["caddy", "watchtower"];

    /// <summary>The app's options, which its init script exports under these names.</summary>
    public static readonly string[] OptionVariables = ["ALLOWED_FRAME_ANCESTORS", "BASE_DOMAIN"];

    /// <summary>Settings of the compose bundle that the app does not offer, so its services run with them empty.</summary>
    public static readonly HashSet<string> Unset =
    [
        // Integrations an operator configures in the compose .env; the app has no option for them.
        "DISCORD_APPLICATION_ID", "DISCORD_BOT_TOKEN", "DISCORD_CLIENT_SECRET", "DISCORD_PUBLIC_KEY",
        "MIGRATION_MODE", "MIGRATION_MONGO_CONNECTION_STRING", "MIGRATION_MONGO_DATABASE_NAME",
        "MIGRATION_NS_API_SECRET", "MIGRATION_NS_URL",
        "RESEND_API_KEY", "RESEND_FROM_ADDRESS", "RESEND_FROM_NAME", "RESEND_WEBHOOK_SECRET",
        "SLACK_BOT_TOKEN", "SLACK_SIGNING_SECRET",
        "TELEGRAM_BOT_TOKEN", "TELEGRAM_WEBHOOK_SECRET_TOKEN",
        "WHATSAPP_ACCESS_TOKEN", "WHATSAPP_APP_SECRET", "WHATSAPP_PHONE_NUMBER_ID", "WHATSAPP_VERIFY_TOKEN",
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        // Home Assistant updates the app; there is no Watchtower for the API to ask.
        "WATCHTOWER_API_TOKEN",
    ];

    /// <summary>What a <c>@@NAME@@</c> in the app's hand-written files stands for.</summary>
    public static IReadOnlyDictionary<string, string> Placeholders(WebImage web, MigrationBaseline baseline)
        => new Dictionary<string, string>(PublishedStack.Placeholders, StringComparer.Ordinal)
        {
            ["BASELINE_APP"] = BaselineApp(baseline.Release.TrimStart('v')),
            ["WEB_IMPORT_CHECK"] = web.ImportCheck,
            ["WEB_NODE_MAJOR"] = web.NodeMajor,
            ["WEB_PNPM_VERSION"] = web.PnpmVersion,
            ["POSTGRES_PORT"] = AppPorts[Postgres].ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

    private static string BaselineApp(string version)
        => Version.Parse(version) > LastReleaseWithoutTheApp
            ? $"{PublishedStack.ImageRepository}/nocturne-home-assistant-${{BUILD_ARCH}}:{version}"
            : "${BUILD_FROM}";

    /// <summary>What the container needs that the compose leaves to the images it no longer runs.</summary>
    private static void Adjust(string service, Dictionary<string, string> env, WebImage web)
    {
        switch (service)
        {
            case Api:
                // ASPNETCORE_URLS replaces HTTP_PORTS, which would also listen on every interface.
                env.Remove("HTTP_PORTS");
                env["ASPNETCORE_URLS"] = $"http://{Loopback}:{AppPorts[Api]}";
                env["DOTNET_RUNNING_IN_CONTAINER"] = "true";
                env[Nocturne.Core.Constants.ServiceNames.ConfigKeys.InstallType] = "home-assistant";
                env[PublishedStack.DiskProbeVariable] = Data;
                break;
            case Web:
                env["PORT"] = AppPorts[Web].ToString(System.Globalization.CultureInfo.InvariantCulture);
                env["HOST"] = Loopback;
                // The compose's environment wins over the image's, as it does in Docker.
                foreach (var (name, value) in web.Environment)
                    env.TryAdd(name, value);
                break;
        }
    }

    /// <summary>Gateway settings Caddy has no counterpart for and does not need.</summary>
    private static readonly Regex IgnoredGatewaySetting = new(
        @"^REVERSEPROXY__CLUSTERS__[^_]+(_[^_]+)*__HTTPREQUEST__ACTIVITYTIMEOUT$", RegexOptions.CultureInvariant);

    private static readonly Regex Placeholder = new(
        @"\$\{(?<name>[A-Z][A-Z0-9_]*)(:-(?<fallback>[^$}]*))?\}", RegexOptions.CultureInvariant);

    public static PipelineStep Step(Func<PipelineStepContext, Task> action)
    {
        var step = new PipelineStep { Name = "home-assistant-app", Action = action };
        step.DependsOn("harden-main-compose");
        step.RequiredBy(WellKnownPipelineSteps.Publish);
        return step;
    }

    public static async Task<IReadOnlyDictionary<string, string>> DefaultsAsync(
        IEnumerable<IResource> resources, CancellationToken cancellationToken)
        => (await PortainerComposePublisherExtensions.EnvVarMetadataEntriesAsync(resources, cancellationToken))
            .Where(entry => entry.Default is not null)
            .ToDictionary(entry => entry.Name, entry => entry.Default!);

    public static RenderedHomeAssistantApp Render(
        string composeYaml,
        IReadOnlyDictionary<string, string> defaults,
        IReadOnlyList<string> secrets,
        string caddyfile,
        WebImage web,
        MigrationBaseline baseline)
    {
        // A secret of a feature the app does not offer stays empty rather than generated.
        secrets = [.. secrets.Where(secret => !Unset.Contains(secret))];
        if (secrets.Count == 0)
            throw new InvalidOperationException("[home-assistant-app] The model has no generated secrets, so the app would start without passwords.");

        var services = Services(composeYaml);
        CheckServices(services);
        var runtime = new SortedSet<string>(secrets.Concat(OptionVariables), StringComparer.Ordinal);

        var ports = AppPorts.ToDictionary(
            pair => pair.Key,
            pair => new Ports(ExposedPort(Service(services, pair.Key), pair.Key), pair.Value),
            StringComparer.Ordinal);

        string EnvFile(string service)
        {
            var env = Environment(Service(services, service), service, runtime, defaults, ports);
            Adjust(service, env, web);
            var text = new StringBuilder(GeneratedNotice);
            foreach (var (name, value) in env)
                text.Append(name).Append('=').Append(value).Append('\n');
            return text.ToString();
        }

        var postgres = Service(services, Postgres);
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["api.env"] = EnvFile(Api),
            ["web.env"] = EnvFile(Web),
            ["postgres.env"] = EnvFile(Postgres),
            ["postgres.args"] = PostgresArgs(postgres),
            ["routes.caddy"] = Routes(Service(services, Gateway), ports),
            ["tls-ask.caddy"] = TlsAsk(caddyfile, ports[Api]),
            ["baseline"] = $"{baseline.MigrationId} {baseline.Release}\n",
            ["secrets"] = string.Concat(secrets.Select(secret => secret + "\n")),
            ["variables"] = string.Concat(runtime.Select(name => name + "\n")),
        };
        return new RenderedHomeAssistantApp(files);
    }

    /// <summary>Where a service listens in the compose, and where it listens in the app.</summary>
    private sealed record Ports(int Compose, int App);

    private static int ExposedPort(YamlMappingNode service, string name)
    {
        var exposed = Sequence(service, "expose");
        return exposed is [var only] && int.TryParse(only, System.Globalization.CultureInfo.InvariantCulture, out var port)
            ? port
            : throw new InvalidOperationException(
                $"[home-assistant-app] {name} exposes [{string.Join(", ", exposed)}] in the compose; the app gives each service one port.");
    }

    private static YamlMappingNode Services(string composeYaml)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(composeYaml))
            yaml.Load(reader);
        return (YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["services"];
    }

    private static void CheckServices(YamlMappingNode services)
    {
        foreach (var (key, node) in services.Children)
        {
            var name = ((YamlScalarNode)key).Value!;
            if (ReplacedServices.Contains(name))
                continue;
            if (!ReadKeys.TryGetValue(name, out var read))
                throw new InvalidOperationException(
                    $"[home-assistant-app] The compose has a {name} service, which the app does not run. Add it to the app's container, or to {nameof(HomeAssistantApp)}.{nameof(ReplacedServices)} if the app does its work another way.");
            foreach (var setting in ((YamlMappingNode)node).Children.Keys.Select(k => ((YamlScalarNode)k).Value!))
            {
                if (!read.Contains(setting) && !ContainerKeys.Contains(setting))
                    throw new InvalidOperationException(
                        $"[home-assistant-app] {name} sets {setting} in the compose, which the app does not reproduce.");
            }

            if (name == Api && ((YamlMappingNode)node).Children.TryGetValue("volumes", out var volumes)
                && ((YamlSequenceNode)volumes).FirstOrDefault(v => !IsDiskProbe(v)) is { } unread)
                throw new InvalidOperationException(
                    $"[home-assistant-app] {name} mounts {unread} in the compose, which the app does not reproduce.");
        }
    }

    private static bool IsDiskProbe(YamlNode volume)
        => volume is YamlMappingNode mount
            && mount.Children.TryGetValue("target", out var target)
            && target is YamlScalarNode { Value: PublishedStack.DiskProbePath };

    private static YamlMappingNode Service(YamlMappingNode services, string name)
        => services.Children.TryGetValue(new YamlScalarNode(name), out var node)
            ? (YamlMappingNode)node
            : throw new InvalidOperationException($"[home-assistant-app] The compose has no {name} service.");

    private static List<string> Sequence(YamlMappingNode service, string key)
        => service.Children.TryGetValue(new YamlScalarNode(key), out var node)
            ? [.. ((YamlSequenceNode)node).Select(item => ((YamlScalarNode)item).Value ?? "")]
            : [];

    private static Dictionary<string, string> RawEnvironment(YamlMappingNode service)
        => service.Children.TryGetValue(new YamlScalarNode("environment"), out var node)
            ? ((YamlMappingNode)node).ToDictionary(
                pair => ((YamlScalarNode)pair.Key).Value!,
                pair => ((YamlScalarNode)pair.Value).Value ?? "")
            : [];

    private static Dictionary<string, string> Environment(
        YamlMappingNode service,
        string serviceName,
        IReadOnlySet<string> runtime,
        IReadOnlyDictionary<string, string> defaults,
        IReadOnlyDictionary<string, Ports> ports)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, raw) in RawEnvironment(service))
        {
            if (raw.Contains('\n'))
                throw new InvalidOperationException($"[home-assistant-app] {serviceName} sets {name} to text that spans lines.");
            env[name] = ToLoopback(Interpolate(raw, name, serviceName, runtime, defaults), name, serviceName, ports);
        }
        return env;
    }

    /// <summary>
    /// Resolves what can be resolved now and keeps <c>${NAME}</c> for what the init script fills,
    /// so a value with a dollar sign left over can only be a placeholder.
    /// </summary>
    private static string Interpolate(
        string raw,
        string name,
        string serviceName,
        IReadOnlySet<string> runtime,
        IReadOnlyDictionary<string, string> defaults)
    {
        var resolved = Placeholder.Replace(raw, match =>
        {
            var variable = match.Groups["name"].Value;
            // Compose reads ${NAME:-fallback} as the fallback when NAME is unset or empty.
            var fallback = match.Groups["fallback"].Value;
            if (runtime.Contains(variable))
                return fallback.Length == 0
                    ? $"${{{variable}}}"
                    : throw new InvalidOperationException(
                        $"[home-assistant-app] {serviceName} sets {name} to \"{raw}\", whose fallback the app's init script cannot apply.");
            if (defaults.TryGetValue(variable, out var value))
                return value.Length == 0 ? fallback : value;
            if (Unset.Contains(variable))
                return fallback;
            throw new InvalidOperationException(
                $"[home-assistant-app] {serviceName} sets {name} from ${{{variable}}}, which the Home Assistant app does not decide. Add it to {nameof(HomeAssistantApp)}.{nameof(Unset)}, give it a published default, or make it an option of the app.");
        });

        if (Placeholder.Replace(resolved, "").Contains('$'))
            throw new InvalidOperationException(
                $"[home-assistant-app] {serviceName} sets {name} to \"{raw}\", whose interpolation the app's init script cannot fill; only ${{NAME}} and ${{NAME:-fallback}} are supported.");
        return resolved;
    }

    private static string ToLoopback(string value, string name, string serviceName, IReadOnlyDictionary<string, Ports> servicePorts)
    {
        foreach (var (service, ports) in servicePorts)
        {
            value = Regex.Replace(
                value,
                $@"(?<scheme>//)?(?<![\w.-]){Regex.Escape(service)}(?::(?<port>\d+))?(?![\w-])",
                match =>
                {
                    // A URL without a port means its scheme's port, which the app does not know.
                    if (!match.Groups["port"].Success && match.Groups["scheme"].Success)
                        throw new InvalidOperationException(
                            $"[home-assistant-app] {serviceName} sets {name} to a URL of {service} without a port, where the app only knows port {ports.Compose}.");
                    if (!match.Groups["port"].Success)
                        return Loopback;
                    if (match.Groups["port"].Value != ports.Compose.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new InvalidOperationException(
                            $"[home-assistant-app] {serviceName} sets {name} to {service} on port {match.Groups["port"].Value}, where the app only knows port {ports.Compose}.");
                    return $"{match.Groups["scheme"].Value}{Loopback}:{ports.App}";
                },
                RegexOptions.CultureInvariant);
        }

        foreach (var other in new[] { Gateway, "caddy", "watchtower" })
        {
            if (Regex.IsMatch(value, $@"//{other}[:/]|^{other}$", RegexOptions.CultureInvariant))
                throw new InvalidOperationException(
                    $"[home-assistant-app] {serviceName} sets {name} to an address of {other}, which the app does not run.");
        }
        return value;
    }

    /// <summary>Postgres's command line in the compose, one argument per line, for the app's run script.</summary>
    private static string PostgresArgs(YamlMappingNode postgres)
    {
        var args = Sequence(postgres, "command");
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] != "-c" || i + 1 >= args.Count || !Regex.IsMatch(args[i + 1], @"^[a-z_]+=\S+$"))
                throw new InvalidOperationException(
                    $"[home-assistant-app] {Postgres}'s command \"{string.Join(' ', args)}\" is not a list of -c name=value settings, which is all the app passes on.");
        }
        return string.Concat(args.Select(arg => arg + "\n"));
    }

    private sealed record Route(string Template, string Cluster)
    {
        /// <summary>The literal part of the template, without the catch-all segment.</summary>
        public string Prefix => IsCatchAll ? Template[..Template.IndexOf("/{**", StringComparison.Ordinal)] : Template;

        public bool IsCatchAll => Template.Contains("{**", StringComparison.Ordinal);

        public int Segments => Prefix.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private sealed class GatewayRouteState
    {
        public string? Path { get; set; }
        public string? Cluster { get; set; }
        public bool CookieAbsent { get; set; }
        public SortedDictionary<int, Dictionary<string, string>> Transforms { get; } = [];
    }

    /// <summary>
    /// The gateway's routes as Caddy <c>handle</c> blocks, most specific first, which is the order
    /// YARP matches them in: more literal segments first, and an exact path before a catch-all
    /// over the same prefix. A route with anything Caddy would not reproduce fails the publish.
    /// </summary>
    private static string Routes(YamlMappingNode gateway, IReadOnlyDictionary<string, Ports> servicePorts)
    {
        var env = RawEnvironment(gateway);
        var routes = new Dictionary<string, GatewayRouteState>(StringComparer.Ordinal);
        var clusters = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (key, value) in env.Where(pair => pair.Key.StartsWith("REVERSEPROXY__", StringComparison.Ordinal)))
        {
            var route = Regex.Match(key, @"^REVERSEPROXY__ROUTES__(?<id>[^_]+)__(?<rest>.+)$");
            var cluster = Regex.Match(key, @"^REVERSEPROXY__CLUSTERS__(?<id>.+?)__DESTINATIONS__destination1__ADDRESS$");
            if (route.Success)
            {
                var id = route.Groups["id"].Value;
                if (!routes.TryGetValue(id, out var current))
                    routes[id] = current = new GatewayRouteState();
                var rest = route.Groups["rest"].Value;
                var headerMatch = Regex.Match(rest, @"^MATCH__HEADERS__(?<index>\d+)__(?<name>.+)$");
                var transform = Regex.Match(rest, @"^TRANSFORMS__(?<index>\d+)__(?<name>.+)$");
                if (rest == "MATCH__PATH")
                    current.Path = value;
                else if (rest == "CLUSTERID")
                    current.Cluster = value;
                else if (headerMatch.Success)
                {
                    if (headerMatch.Groups["index"].Value != "0")
                        throw new InvalidOperationException($"[home-assistant-app] Gateway route {id} has a header match the app's Caddy routes do not reproduce.");
                    switch (headerMatch.Groups["name"].Value)
                    {
                        case "NAME" when value == "Cookie":
                            current.CookieAbsent = true;
                            break;
                        case "MODE" when value == "NotExists":
                            current.CookieAbsent = true;
                            break;
                        case "ISCASESENSITIVE" when value == "False":
                            current.CookieAbsent = true;
                            break;
                        default:
                            throw new InvalidOperationException($"[home-assistant-app] Gateway route {id} has a header match the app's Caddy routes do not reproduce.");
                    }
                }
                else if (transform.Success)
                {
                    var index = int.Parse(transform.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture);
                    if (!current.Transforms.TryGetValue(index, out var set))
                        current.Transforms[index] = set = new Dictionary<string, string>(StringComparer.Ordinal);
                    set[transform.Groups["name"].Value] = value;
                }
                else
                    throw new InvalidOperationException(
                        $"[home-assistant-app] The gateway sets {key}, which the app's Caddy routes do not reproduce.");
            }
            else if (cluster.Success)
                clusters[cluster.Groups["id"].Value] = value;
            else if (!IgnoredGatewaySetting.IsMatch(key))
                throw new InvalidOperationException(
                    $"[home-assistant-app] The gateway sets {key}, which the app's Caddy routes do not reproduce.");
        }

        // The edge transforms leave the forwarded headers and the Host as the edge set them, which
        // is what Caddy's reverse_proxy does by default.
        var edge = new Dictionary<string, string>
        {
            ["X-Forwarded"] = "Off",
            ["HeaderPrefix"] = "X-Forwarded-",
            ["RequestHeaderOriginalHost"] = "True",
        };
        var parsed = routes.Select(pair =>
        {
            var state = pair.Value;
            if (state.Path is null || state.Cluster is null)
                throw new InvalidOperationException($"[home-assistant-app] Gateway route {pair.Key} has no path or no cluster.");
            if (!Regex.IsMatch(state.Path, @"^(/[\w.-]+)*(/{\*\*[\w-]+})?$|^/{\*\*[\w-]+}$"))
                throw new InvalidOperationException(
                    $"[home-assistant-app] Gateway route {pair.Key} matches \"{state.Path}\"; the app's Caddy routes take literal paths with an optional trailing catch-all.");
            var allTransforms = state.Transforms.Values.SelectMany(items => items).ToArray();
            var removals = allTransforms.Where(item => item.Key == "RequestHeaderRemove").Select(item => item.Value).Order(StringComparer.Ordinal).ToArray();
            var forwarded = allTransforms.Where(item => item.Key != "RequestHeaderRemove").ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
            if ((allTransforms.Length > 0 && !forwarded.OrderBy(item => item.Key).SequenceEqual(edge.OrderBy(item => item.Key))) ||
                removals.Any(header => header is not ("X-Instance-Key" or "X-Instance-Service" or "X-Nocturne-Client-Ip" or "X-Nocturne-Client-Ip-Signature")))
                throw new InvalidOperationException(
                    $"[home-assistant-app] Gateway route {pair.Key} has transforms Caddy does not reproduce.");
            return (Route: new Route(state.Path, state.Cluster), state.CookieAbsent, RemoveHeaders: removals);
        }).OrderByDescending(item => item.Route.Segments)
          .ThenBy(item => item.Route.IsCatchAll)
          .ThenBy(item => item.Route.Prefix, StringComparer.Ordinal)
          .ThenByDescending(item => item.CookieAbsent)
          .ToList();

        var upstreams = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string Upstream(string clusterId, IReadOnlyList<string> removeHeaders)
        {
            if (!clusters.TryGetValue(clusterId, out var address))
                throw new InvalidOperationException($"[home-assistant-app] The gateway routes to {clusterId}, which has no destination.");
            var service = Regex.Match(address, @"^http://(?<service>[\w-]+)$").Groups["service"].Value;
            if (!servicePorts.TryGetValue(service, out var ports))
                throw new InvalidOperationException($"[home-assistant-app] The gateway routes to {address}, which the app does not run.");
            var suffix = removeHeaders.Count == 0 ? "" : "_" + string.Join("_", removeHeaders.Select(header => header.Replace("X-", "", StringComparison.Ordinal).Replace('-', '_')));
            var snippet = "to_" + service.Replace('-', '_') + suffix;
            var blocks = new StringBuilder("reverse_proxy ").Append(Loopback).Append(':').Append(ports.App).Append(" {\n\t\theader_up X-Forwarded-For {client_ip}\n");
            foreach (var header in removeHeaders)
                blocks.Append("\t\theader_up -").Append(header).Append('\n');
            blocks.Append("\t}\n");
            upstreams[snippet] = blocks.ToString();
            return snippet;
        }

        var handles = new StringBuilder();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var matcherIndex = 0;
        foreach (var item in parsed)
        {
            var route = item.Route;
            var snippet = Upstream(route.Cluster, item.RemoveHeaders);
            if (item.CookieAbsent)
            {
                var matcher = "route_" + matcherIndex++;
                var paths = route.IsCatchAll ? $"{route.Prefix} {route.Prefix}/*" : route.Prefix;
                handles.Append("\t\t@").Append(matcher).Append(" {\n\t\t\tpath ").Append(paths)
                    .Append("\n\t\t\tnot header Cookie *\n")
                    .Append("\t\t\tnot path_regexp traversal_").Append(matcher)
                    .Append(" (?i)(^|/)(\\.|%2e){1,2}(/|$)\n\t\t}\n")
                    .Append("\t\thandle @").Append(matcher).Append(" {\n\t\t\timport ").Append(snippet).Append("\n\t\t}\n");
                continue;
            }
            // A handle takes one path matcher, so a catch-all, which YARP also matches on its bare
            // prefix, is two handles in a row.
            string[] matchers = route switch
            {
                { IsCatchAll: true, Prefix: "" } => [""],
                { IsCatchAll: true } => [$" {route.Prefix}", $" {route.Prefix}/*"],
                _ => [$" {route.Prefix}"],
            };
            // A bare prefix an exact route already took stays with it, as in YARP, where the exact
            // route is the more specific; a second handle for it would never be reached.
            foreach (var matcher in matchers.Where(emitted.Add))
                handles.Append("\t\thandle").Append(matcher).Append(" {\n\t\t\timport ").Append(snippet).Append("\n\t\t}\n");
        }

        if (parsed.Count == 0 || parsed[^1].Route is not { IsCatchAll: true, Prefix: "" })
            throw new InvalidOperationException("[home-assistant-app] The gateway has no route for every other path, so the app's Caddy would answer 404 for the web app.");

        var text = new StringBuilder(GeneratedNotice);
        text.Append("# The gateway's routes. Caddy is the only hop in the app, so it names the client as the\n");
        text.Append("# bundled Caddy does in front of the gateway.\n");
        foreach (var (snippet, reverseProxy) in upstreams)
        {
            text.Append('(').Append(snippet).Append(") {\n\t").Append(reverseProxy).Append("}\n\n");
        }
        text.Append("(nocturne_routes) {\n\troute {\n").Append(handles).Append("\t}\n}\n");
        return text.ToString();
    }

    /// <summary>The bundled Caddyfile's on-demand TLS check, aimed at the API in the app.</summary>
    private static string TlsAsk(string caddyfile, Ports api)
    {
        var ask = Regex.Match(caddyfile, $@"^\s*ask\s+http://{Regex.Escape(Api)}:(?<port>\d+)(?<path>/\S*)\s*$", RegexOptions.Multiline);
        if (!ask.Success)
            throw new InvalidOperationException($"[home-assistant-app] The bundled Caddyfile has no on_demand_tls ask aimed at {Api}.");
        if (ask.Groups["port"].Value != api.Compose.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidOperationException($"[home-assistant-app] The bundled Caddyfile asks {Api} on port {ask.Groups["port"].Value}, where the app only knows port {api.Compose}.");
        return GeneratedNotice + $"ask http://{Loopback}:{api.App}{ask.Groups["path"].Value}\n";
    }
}
