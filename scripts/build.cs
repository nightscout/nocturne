// scripts/build.cs
//
// Build Nocturne containers locally or in CI.
//
// Usage:
//   dotnet run scripts/build.cs                     # build with tag "dev", no push
//   dotnet run scripts/build.cs v1.2.3              # build with tag "v1.2.3", no push
//   dotnet run scripts/build.cs develop --push      # build and push with tag "develop"
//
// ":latest" is the latest release and ":develop" follows main; CI publishes both
// (.github/workflows/docker-publish.yml), so a local push should use neither without reason.
//
// Environment variables (optional):
//   REGISTRY          Container registry       (default: ghcr.io)
//   IMAGE_REPOSITORY  Image repository         (default: detected from git remote)
//   CONTAINER_RID       .NET RID for API, Gateway  (default: host arch — linux-x64 or linux-arm64)
//   CONTAINER_PLATFORM  Docker platform for Web    (default: host arch — linux/amd64 or linux/arm64)
//   SKIP_API          Skip API container build (default: false)
//   SKIP_WEB          Skip Web container build (default: false)
//   SKIP_GATEWAY      Skip Gateway container build (default: false)

#:project Shared/Shared.csproj

using static ProcessHelpers;

var repoRoot = Directory.GetCurrentDirectory();
var version = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : "dev";
var push = args.Contains("--push");
var registry = Environment.GetEnvironmentVariable("REGISTRY") ?? "ghcr.io";
var imageRepository = Environment.GetEnvironmentVariable("IMAGE_REPOSITORY");
var skipApi = Environment.GetEnvironmentVariable("SKIP_API") == "true";
var skipWeb = Environment.GetEnvironmentVariable("SKIP_WEB") == "true";
var skipGateway = Environment.GetEnvironmentVariable("SKIP_GATEWAY") == "true";
var hostIsArm64 = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
var containerRid = Environment.GetEnvironmentVariable("CONTAINER_RID") ?? (hostIsArm64 ? "linux-arm64" : "linux-x64");
var containerPlatform = Environment.GetEnvironmentVariable("CONTAINER_PLATFORM") ?? (hostIsArm64 ? "linux/arm64" : "linux/amd64");

if (string.IsNullOrEmpty(imageRepository))
{
    var remoteUrl = RunCapture("git", ["remote", "get-url", "origin"]).Trim();
    imageRepository = ExtractGitHubRepo(remoteUrl);
}

Console.WriteLine("==> Build configuration");
Console.WriteLine($"    Version:    {version}");
Console.WriteLine($"    Registry:   {registry}");
Console.WriteLine($"    Repository: {imageRepository}");
Console.WriteLine($"    Push:       {(push ? "yes" : "no")}");
Console.WriteLine();

// Step 1: Prepare
Console.WriteLine("==> Preparing build environment");

Console.WriteLine("    Restoring .NET dependencies");
Run("dotnet", ["restore", "--verbosity", "quiet"]);

Console.WriteLine("    Installing web dependencies");
Run("pnpm", ["install", "--frozen-lockfile"], workingDir: Path.Combine(repoRoot, "src", "Web"));

Console.WriteLine("    Building bridge package");
Run("pnpm", ["run", "build"], workingDir: Path.Combine(repoRoot, "src", "Web", "packages", "bridge"));

// Step 1b: Generate architectural diagrams
Console.WriteLine("==> Generating architectural diagrams");
Run("dotnet", ["tool", "restore", "--verbosity", "quiet"]);
Run("dotnet", ["build", "tools/Nocturne.Tools.DiagramGen/Nocturne.Tools.DiagramGen.csproj", "-c", "Release", "--verbosity", "quiet"]);
Run("bash", ["scripts/diagrams/generate-diagrams.sh"]);

// Step 2: Generate API client
Console.WriteLine("==> Generating API client");
Run("dotnet", ["build", "-c", "Release", "src/API/Nocturne.API/Nocturne.API.csproj", "--verbosity", "quiet"]);

// Step 3: Verify generated files
Console.WriteLine("==> Verifying generated API client files");
var generatedDir = Path.Combine(repoRoot, "src", "Web", "packages", "app", "src", "lib", "api", "generated");
var requiredFiles = new[] { "passkeys", "patientRecords", "chartDatas", "profiles", "alerts" };
var clientDir = Path.Combine(repoRoot, "src", "Web", "packages", "api-client", "src");
var missingClient = new[] { "nocturne-api-client.ts", "schemas.ts", "credential-routes.ts", "scope-rules.ts", "openapi.json" }
    .Where(f => !File.Exists(Path.Combine(clientDir, f))).ToList();

if (missingClient.Count > 0)
{
    Console.Error.WriteLine($"ERROR: Missing generated client files: {string.Join(", ", missingClient)}");
    return 1;
}

var missing = requiredFiles.Where(f => !File.Exists(Path.Combine(generatedDir, $"{f}.generated.remote.ts"))).ToList();

if (missing.Count > 0)
{
    Console.Error.WriteLine($"ERROR: Missing generated remote files: {string.Join(", ", missing)}");
    return 1;
}

var remoteCount = Directory.GetFiles(generatedDir, "*.generated.remote.ts").Length;
Console.WriteLine($"    Found {remoteCount} generated remote files");
if (remoteCount < 40)
{
    Console.Error.WriteLine($"ERROR: Expected at least 40 generated remote files but found only {remoteCount}");
    return 1;
}

// Step 4: Build API container
if (!skipApi)
{
    // The API refuses to start without the nocturne_alerts cdylib, and packs it only when it
    // exists at publish time.
    Console.WriteLine("==> Building nocturne_alerts native library");
    var nativeProperties = AlertsNativeBuild.BuildForContainer(repoRoot, containerRid);
    if (nativeProperties is null)
        return 1;

    Console.WriteLine("==> Building API container");
    List<string> publishArgs =
    [
        "publish",
        "src/API/Nocturne.API/Nocturne.API.csproj",
        "-c", "Release",
        "-r", containerRid,
        "-p:PublishProfile=DefaultContainer",
        $"-p:ContainerRepository={imageRepository}/nocturne-api",
        $"-p:ContainerImageTag={version}",
        .. nativeProperties,
    ];

    if (push)
        publishArgs.Add($"-p:ContainerRegistry={registry}");

    Run("dotnet", [.. publishArgs]);
    Console.WriteLine($"    Tagged: {imageRepository}/nocturne-api:{version}");
}
else
{
    Console.WriteLine("==> Skipping API container (SKIP_API=true)");
}

// Step 5: Build Web container
if (!skipWeb)
{
    Console.WriteLine("==> Building Web container");
    var dockerArgs = new List<string>
    {
        "buildx", "build",
        "--platform", containerPlatform,
        "--tag", $"{registry}/{imageRepository}/nocturne-web:{version}",
        "--file", Path.Combine(repoRoot, "Dockerfile.web"),
    };

    if (push)
        dockerArgs.Add("--push");
    else
        dockerArgs.Add("--load");

    dockerArgs.Add(repoRoot);
    Run("docker", [.. dockerArgs]);
    Console.WriteLine($"    Tagged: {registry}/{imageRepository}/nocturne-web:{version}");
}
else
{
    Console.WriteLine("==> Skipping Web container (SKIP_WEB=true)");
}

// Step 6: Build Gateway container
if (!skipGateway)
{
    Console.WriteLine("==> Building Gateway container");
    List<string> gatewayArgs =
    [
        "publish",
        "src/Gateway/Nocturne.Gateway/Nocturne.Gateway.csproj",
        "-c", "Release",
        "-r", containerRid,
        "-p:PublishProfile=DefaultContainer",
        $"-p:ContainerRepository={imageRepository}/nocturne-gateway",
        $"-p:ContainerImageTag={version}",
    ];

    if (push)
        gatewayArgs.Add($"-p:ContainerRegistry={registry}");

    // See the digest rule in the header of .github/workflows/docker-publish.yml.
    Run("dotnet", [.. gatewayArgs], env: new() { ["SOURCE_DATE_EPOCH"] = "0" });
    Console.WriteLine($"    Tagged: {imageRepository}/nocturne-gateway:{version}");
}
else
{
    Console.WriteLine("==> Skipping Gateway container (SKIP_GATEWAY=true)");
}

Console.WriteLine();
Console.WriteLine("==> Build complete!");
Console.WriteLine($"    nocturne-api:{version}");
Console.WriteLine($"    nocturne-web:{version}");
Console.WriteLine($"    nocturne-gateway:{version}");

return 0;

static string ExtractGitHubRepo(string remoteUrl)
{
    // Handles both HTTPS and SSH remote URLs
    // https://github.com/owner/repo.git -> owner/repo
    // git@github.com:owner/repo.git    -> owner/repo
    var match = System.Text.RegularExpressions.Regex.Match(
        remoteUrl, @"github\.com[:/](.+?)(?:\.git)?$");
    return match.Success ? match.Groups[1].Value.ToLowerInvariant() : throw new InvalidOperationException(
        $"Could not detect IMAGE_REPOSITORY from git remote: {remoteUrl}. Set IMAGE_REPOSITORY env var.");
}
