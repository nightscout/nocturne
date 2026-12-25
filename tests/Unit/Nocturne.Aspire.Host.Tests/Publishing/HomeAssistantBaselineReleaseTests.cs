using System.Diagnostics;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// Runs the Home Assistant app's <c>baseline-release</c> script with its absolute paths moved under a
/// temporary directory, a <c>psql</c> that answers from files and a <c>dotnet</c> that records its call.
/// </summary>
[Trait("Category", "Guard")]
public sealed class HomeAssistantBaselineReleaseTests : IDisposable
{
    private const string Baseline = "20270101000000_LastOfTheRelease";
    private const string Older = "20261212000000_Older";

    private readonly string _root = Directory.CreateTempSubdirectory("nocturne-baseline-").FullName;

    private sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute() => Skip = NotOnWindows;
    }

    private sealed class LinuxTheoryAttribute : TheoryAttribute
    {
        public LinuxTheoryAttribute() => Skip = NotOnWindows;
    }

    private static string? NotOnWindows => OperatingSystem.IsWindows() ? "The app's scripts run on Linux." : null;

    public HomeAssistantBaselineReleaseTests()
    {
        Write("usr/share/nocturne/baseline", $"{Baseline} v0.5.0\n");
        Write("run/nocturne/postgres.env", "POSTGRES_USER=nocturne\nPOSTGRES_PASSWORD=secret\nPOSTGRES_DB=nocturne\n");
        Write("run/nocturne/baseline.env", "SETTING=of the older release\n");
        Write("opt/nocturne/baseline/api/Nocturne.API.dll", "");
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Script("bin/s6-setuidgid", "shift; exec \"$@\"");
        // Answers the two questions of the script from the last applied migration, or from none.
        Script("bin/psql", $$"""
            sql="${*: -1}"
            printf '%s\n' "$sql" >> "{{_root}}/sql"
            case "$sql" in
              *to_regclass*) [[ -e "{{_root}}/last" ]] && echo t || echo f ;;
              *) id=$(sed "s/.*= *'\([^']*\)'.*/\1/; s/.*< '\([^']*\)'.*/\1/" <<< "$sql"); last=$(cat "{{_root}}/last")
                 [[ -n "$last" ]] || exit 0
                 older=f; [[ ! "$last" < "$id" ]] || older=t
                 case "$sql" in *">="*) [[ $older == t ]] && echo f || echo t ;; *) echo $older ;; esac ;;
            esac
            """);
        Script("usr/share/dotnet/dotnet", $"echo \"$PWD $* $SETTING\" >> '{_root}/calls'; exit \"$(cat '{_root}/exit' 2>/dev/null || echo 0)\"");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Unfinished => Path.Combine(_root, "data", "baseline-unfinished");

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Script(string relative, string body)
    {
        Write(relative, "#!/bin/bash\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(_root, relative), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private int Run(string verb) => RunAppScript(Path.Combine("scripts", "baseline-release"), arguments: verb);

    private int RunAppScript(string relative, Func<string, string>? edit = null, params string[] arguments)
    {
        var script = File.ReadAllText(Path.Combine(
            RepoTree.Root, "src", "Aspire", "Nocturne.Aspire.Host", "home-assistant", "nocturne", "rootfs", "etc", "s6-overlay", relative));
        foreach (var directory in new[] { "/opt/nocturne/", "/data/", "/run/nocturne", "/usr/share/", "/etc/s6-overlay/" })
            script = script.Replace(directory, _root + directory, StringComparison.Ordinal);
        script = script.Replace("@@POSTGRES_MAJOR@@", "17", StringComparison.Ordinal);
        Write("script", edit is null ? script : edit(script));

        var start = new ProcessStartInfo("bash", [Path.Combine(_root, "script"), .. arguments]) { RedirectStandardOutput = true };
        start.Environment["PATH"] = Path.Combine(_root, "bin") + ":" + Environment.GetEnvironmentVariable("PATH");
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    [LinuxTheory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(Older, true)]
    [InlineData(Baseline, false)]
    [InlineData("20270202000000_Newer", false)]
    public void OnlyADatabaseFromBeforeTheBaselineNeedsTheOlderRelease(string? last, bool needed)
    {
        if (last is not null)
            Write("last", last);

        Run("needed").Should().Be(needed ? 0 : 1);
    }

    [LinuxFact]
    public void AnImageThatCarriesNoReleaseLeavesTheDatabaseToTheApi()
    {
        Write("last", Older);
        Directory.Delete(Path.Combine(_root, "opt", "nocturne", "baseline", "api"), recursive: true);

        Run("needed").Should().Be(1);
    }

    [LinuxFact]
    public void TheOlderReleaseMigratesWithItsOwnSettings()
    {
        Run("migrate").Should().Be(0);

        File.ReadAllText(Path.Combine(_root, "calls")).Should().Be(
            $"{_root}/opt/nocturne/baseline/api Nocturne.API.dll migrate of the older release\n");
        File.Exists(Unfinished).Should().BeFalse();
    }

    [LinuxFact]
    public void AReleaseWithItsOwnRuntimeRunsOnIt()
    {
        Script("opt/nocturne/baseline/dotnet/dotnet", $"echo \"$DOTNET_ROOT\" >> '{_root}/carried'");

        Run("migrate").Should().Be(0);

        File.ReadAllText(Path.Combine(_root, "carried")).Should().Be($"{_root}/opt/nocturne/baseline/dotnet\n");
        File.Exists(Path.Combine(_root, "calls")).Should().BeFalse();
    }

    [LinuxFact]
    public void AMigrateThatFailedBeforeTheBaselineRunsAgain()
    {
        Write("last", Older);
        Write("exit", "1");

        Run("migrate").Should().Be(1);

        Run("needed").Should().Be(0);
    }

    [LinuxFact]
    public void AMigrateThatFailedWithPostgresGoneRunsAgain()
    {
        Write("last", Baseline);
        Write("exit", "1");
        Script("bin/psql", "exit 2");

        Run("migrate").Should().Be(1);

        File.Exists(Unfinished).Should().BeTrue();
    }

    [LinuxFact]
    public void AMigrateThatOnlyLeftPassesUndoneDoesNotKeepThisVersionFromStarting()
    {
        Write("last", Baseline);
        Write("exit", "1");

        Run("migrate").Should().Be(0);

        Run("needed").Should().Be(1);
    }

    [LinuxFact]
    public void AStopReachesTheMigrateWhichRunsAgainThoughTheBaselineIsRecorded()
    {
        Write("last", Baseline);
        // The script's own process is the one s6 signals.
        Script("usr/share/dotnet/dotnet", $"trap 'sleep 0.3; kill -0 \"$PPID\" && echo stopped >> \"{_root}/calls\"; exit 143' TERM\nsleep 0.5\nkill -TERM \"$PPID\"\nfor _ in $(seq 100); do sleep 0.1; done");

        Run("migrate").Should().Be(143);

        File.ReadAllText(Path.Combine(_root, "calls")).Should().Be("stopped\n", "Postgres stops once the script has ended");
        Run("needed").Should().Be(0);
        Write("usr/share/nocturne/baseline", "20270301000000_Later v0.6.0\n");
        Write("last", "20270301000000_Later");
        Run("needed").Should().Be(1, "the mark is for the release that did not finish");
    }

    [LinuxFact]
    public void TheHistoryIsReadAsTheApiReadsIt()
    {
        Write("last", Older);
        Run("needed");

        File.ReadAllText(Path.Combine(_root, "sql")).Should().Be(
            "SELECT to_regclass('\"__EFMigrationsHistory\"') IS NOT NULL\n" +
            $"SELECT max(\"MigrationId\" COLLATE \"C\") < '{Baseline}' FROM \"__EFMigrationsHistory\"\n");
    }

    [LinuxTheory]
    [InlineData(0, "baseline-release migrate\n")]
    [InlineData(1, "api\n")]
    public void TheApiServiceRunsTheOlderReleaseFirstWhenItIsNeeded(int needed, string ran)
    {
        Script("etc/s6-overlay/scripts/wait-postgres", "exit 0");
        Script("etc/s6-overlay/scripts/baseline-release",
            $"[[ $1 != needed ]] || exit {needed}\necho \"baseline-release $1\" >> '{_root}/calls'");
        Script("usr/share/dotnet/dotnet", $"echo api >> '{_root}/calls'");
        Write("run/nocturne/api.env", "SETTING=1\n");
        Directory.CreateDirectory(Path.Combine(_root, "opt", "nocturne", "api"));

        RunAppScript(Path.Combine("s6-rc.d", "nocturne-api", "run")).Should().Be(0);

        File.ReadAllText(Path.Combine(_root, "calls")).Should().Be(ran);
    }

    [LinuxFact]
    public void TheOlderReleaseGetsItsOwnTemplateFilledAndTheSecretsOnlyItNames()
    {
        Script("bin/caddy", "exit 0");
        Write("usr/share/nocturne/secrets", "NEW\n");
        Write("usr/share/nocturne/variables", "NEW\n");
        foreach (var service in new[] { "api", "web", "postgres" })
            Write($"usr/share/nocturne/{service}.env", "NEW=${NEW}\n");
        Write("opt/nocturne/baseline/settings/secrets", "GONE\nNEW\n");
        Write("opt/nocturne/baseline/settings/variables", "GONE\nNEW\nOLD_OPTION\n");
        Write("opt/nocturne/baseline/settings/api.env", "A=${GONE}\nB=${NEW}\nC=${OLD_OPTION}\n");
        Write("data/secrets.env", "GONE=kept\nNEW=current\n");

        RunAppScript(Path.Combine("scripts", "init-nocturne"), script =>
            // Its functions, without the calls that end it.
            script[..script.IndexOf("\nread_options\ncase", StringComparison.Ordinal)] +
            "\nchown() { :; }\nbashio::log.fatal() { echo \"$*\" >&2; }\nbashio::exit.nok() { exit 1; }\n" +
            "BASE_DOMAIN= NOCTURNE_HTTPS= TRUSTED_PROXIES= NOCTURNE_CERTFILE= NOCTURNE_KEYFILE=\nload_secrets\nrender_settings\n")
            .Should().Be(0);

        File.ReadAllText(Path.Combine(_root, "run", "nocturne", "baseline.env")).Should().Be("A=kept\nB=current\nC=\n");
        File.ReadAllText(Path.Combine(_root, "run", "nocturne", "api.env")).Should().Be("NEW=current\n");
    }
}
