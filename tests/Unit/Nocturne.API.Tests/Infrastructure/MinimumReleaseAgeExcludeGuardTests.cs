using System.Globalization;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// An entry of <c>minimumReleaseAgeExclude</c> in <c>pnpm-workspace.yaml</c> ends with the date its version was
/// published (<c># published YYYY-MM-DD</c>) and is dropped once that date is more than <see cref="MaxAgeDays"/>
/// days old: the one-day release-age cutoff plus two days' grace.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class MinimumReleaseAgeExcludeGuardTests
{
    private const string WorkspaceFile = "src/Web/pnpm-workspace.yaml";

    private const string Key = "minimumReleaseAgeExclude:";

    private const string Marker = "# published ";

    private const int MaxAgeDays = 3;

    private sealed record Entry(string Name, DateOnly? Published);

    [Fact]
    public void Every_release_age_exclude_names_its_publish_date_and_is_dropped_once_aged()
    {
        var yaml = File.ReadAllText(Path.Combine(RepoTree.Root, WorkspaceFile));
        var today = DateOnly.FromDateTime(TimeProvider.System.GetUtcNow().UtcDateTime);

        Problems(yaml, today).Should().BeEmpty();
    }

    [Fact]
    public void An_entry_published_the_day_before_is_accepted()
    {
        var yaml = Block("  - svelte@5.61.1 # published 2026-12-15");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().BeEmpty();
    }

    [Fact]
    public void An_entry_published_after_today_is_named()
    {
        var yaml = Block("  - svelte@5.61.1 # published 2027-12-15");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("svelte@5.61.1").And.Contain("after");
    }

    [Fact]
    public void A_comment_line_inside_the_list_does_not_end_it()
    {
        var yaml = Block("  - svelte@5.61.1 # published 2026-12-15", "  # why the next one", "  - old@1.0.0 # published 2026-12-01");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("old@1.0.0").And.Contain("drop");
    }

    [Fact]
    public void A_comment_after_the_key_still_reads_the_entries()
    {
        var yaml = "minimumReleaseAgeExclude: # see above\n  - old@1.0.0 # published 2026-12-01\n";

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle().Which.Should().Contain("old@1.0.0");
    }

    [Fact]
    public void A_list_written_on_the_key_line_is_named()
    {
        Problems("minimumReleaseAgeExclude: [old@1.0.0]\n", new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("one entry per line");
    }

    [Fact]
    public void An_entry_without_a_publish_date_is_named()
    {
        var yaml = Block("  - svelte@5.61.1");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("svelte@5.61.1").And.Contain("publish date");
    }

    [Fact]
    public void An_entry_with_an_unreadable_date_is_named()
    {
        var yaml = Block("  - svelte@5.61.1 # published 2026-13-45");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("svelte@5.61.1").And.Contain("publish date");
    }

    [Fact]
    public void An_entry_older_than_three_days_is_named_with_the_instruction_to_drop_it()
    {
        var yaml = Block("  - openapi-remote-codegen@0.10.1 # published 2026-12-12", "  - svelte@5.61.1 # published 2026-12-15");

        Problems(yaml, new DateOnly(2026, 12, 16)).Should().ContainSingle()
            .Which.Should().Contain("openapi-remote-codegen@0.10.1").And.Contain("drop");
    }

    [Fact]
    public void An_entry_exactly_three_days_old_is_still_accepted_and_one_day_more_is_not()
    {
        var yaml = Block("  - svelte@5.61.1 # published 2026-12-15");

        Problems(yaml, new DateOnly(2026, 12, 18)).Should().BeEmpty();
        Problems(yaml, new DateOnly(2026, 12, 19)).Should().ContainSingle();
    }

    [Fact]
    public void Only_the_entries_of_the_exclude_list_are_read()
    {
        var yaml = "overrides:\n  - old@1.0.0\nminimumReleaseAgeExclude:\n  - svelte@5.61.1 # published 2026-12-15\n\nnext:\n  - other@1.0.0\n";

        Entries(yaml).Entries.Should().ContainSingle()
            .Which.Should().Be(new Entry("svelte@5.61.1", new DateOnly(2026, 12, 15)));
    }

    [Fact]
    public void A_list_with_no_entries_has_no_problems()
    {
        Problems("minimumReleaseAgeExclude:\n", new DateOnly(2026, 12, 16)).Should().BeEmpty();
        Problems("name: web\n", new DateOnly(2026, 12, 16)).Should().BeEmpty();
    }

    private static string Block(params string[] lines) =>
        "minimumReleaseAgeExclude:\n" + string.Join('\n', lines) + "\n";

    private static List<string> Problems(string yaml, DateOnly today)
    {
        var problems = new List<string>();
        var (entries, flow) = Entries(yaml);
        if (flow)
        {
            problems.Add("minimumReleaseAgeExclude is not written one entry per line, so its entries cannot be checked.");
        }

        foreach (var entry in entries)
        {
            if (entry.Published is not { } published)
            {
                problems.Add($"{entry.Name} has no readable publish date; end the entry with '{Marker}YYYY-MM-DD'.");
            }
            else if (published > today)
            {
                problems.Add($"{entry.Name} was published {published:yyyy-MM-dd}, after {today:yyyy-MM-dd}; correct the date.");
            }
            else if (today.DayNumber - published.DayNumber > MaxAgeDays)
            {
                problems.Add($"{entry.Name} was published {published:yyyy-MM-dd}, more than {MaxAgeDays} days before {today:yyyy-MM-dd}; drop it from minimumReleaseAgeExclude.");
            }
        }

        return problems;
    }

    private static (List<Entry> Entries, bool Flow) Entries(string yaml)
    {
        var entries = new List<Entry>();
        var inList = false;
        var flow = false;
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inList)
            {
                if (line.StartsWith(Key, StringComparison.Ordinal))
                {
                    var rest = line[Key.Length..].Trim();
                    inList = rest.Length == 0 || rest[0] == '#';
                    flow = !inList;
                }

                continue;
            }

            if (line.Trim().Length == 0 || line.TrimStart()[0] == '#')
            {
                continue;
            }

            var item = line.TrimStart();
            if (!item.StartsWith("- ", StringComparison.Ordinal))
            {
                break;
            }

            var body = item[2..];
            var marker = body.IndexOf(Marker, StringComparison.Ordinal);
            var name = (marker < 0 ? body : body[..marker]).Trim();
            DateOnly? published = marker >= 0
                && DateOnly.TryParseExact(body[(marker + Marker.Length)..].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : null;
            entries.Add(new Entry(name, published));
        }

        return (entries, flow);
    }
}
