using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Jobs;

/// <summary>
/// A per-tenant job whose row is due again at the time its run started comes before every recurring row, so with no cap it
/// takes the slots that the alert sweep needs.
/// </summary>
[Trait("Category", "Guard")]
public partial class BackfillJobsGuardTests
{
    [Fact]
    public void A_job_of_each_tenant_that_resumes_at_once_has_a_cap()
    {
        var resuming = Directory.EnumerateFiles(Path.Combine(RepositoryRoot.Path, "src", "API"), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetFileNameWithoutExtension(path), Source: File.ReadAllText(path)))
            .Where(file => file.Source.Contains(nameof(IScheduledJob)) && ResumesAtOnce().IsMatch(file.Source)
                && !file.Source.Contains($"{nameof(JobEnrolment)}.{nameof(JobEnrolment.Platform)};"))
            .ToList();

        resuming.Should().HaveCountGreaterThan(6, "the backfills are found by how they resume");
        resuming.Where(file => !file.Source.Contains($"int {nameof(IScheduledJob.MaxConcurrency)} =>"))
            .Select(file => file.Name).Should().BeEmpty();
    }

    [GeneratedRegex(@"JobOutcome\.Resume\([^;]*[\s(]run\.StartedAt\)")]
    private static partial Regex ResumesAtOnce();
}
