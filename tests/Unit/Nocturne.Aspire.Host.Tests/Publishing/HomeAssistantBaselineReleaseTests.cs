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
            case "$sql" in
              *to_regclass*) [[ -e "{{_root}}/last" ]] && echo t || echo f ;;
              *) id=$(sed "s/.*< '\([^']*\)'.*/\1/" <<< "$sql"); last=$(cat "{{_root}}/last")
                 [[ -n "$last" ]] || exit 0
                 [[ "$last" < "$id" ]] && echo t || echo f ;;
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

    private int Run(string verb)
    {
        var script = File.ReadAllText(Path.Combine(
            RepoTree.Root, "src", "Aspire", "Nocturne.Aspire.Host", "home-assistant", "nocturne", "rootfs", "etc", "s6-overlay", "scripts", "baseline-release"));
        foreach (var directory in new[] { "/opt/nocturne/", "/data/", "/run/nocturne/", "/usr/share/" })
            script = script.Replace(directory, _root + directory, StringComparison.Ordinal);
        Write("script", script);

        var start = new ProcessStartInfo("bash", [Path.Combine(_root, "script"), verb]) { RedirectStandardOutput = true };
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
    public void AMigrateThatDidNotFinishRunsAgainThoughTheBaselineIsRecorded()
    {
        Write("exit", "3");
        Run("migrate").Should().Be(3);
        Write("last", Baseline);

        Run("needed").Should().Be(0);

        Write("usr/share/nocturne/baseline", "20270301000000_Later v0.6.0\n");
        Write("last", "20270301000000_Later");
        Run("needed").Should().Be(1, "the mark is for the release that did not finish");
    }
}
