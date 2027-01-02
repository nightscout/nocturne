using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A row that is due again at the time its run started comes before every recurring row, so the jobs that resume so share
/// <see cref="BackfillJobs.MaxConcurrency"/>, or the alert sweep waits for a slot.
/// </summary>
[Trait("Category", "Guard")]
public class BackfillJobsGuardTests
{
    /// <summary>Jobs that resume at once in another group, each with why it can hold few slots.</summary>
    private static readonly IReadOnlyDictionary<string, string> Apart = new Dictionary<string, string>
    {
        ["DeduplicationRunJob"] = "a person requests it, one run at a time",
        ["MigrationRunJob"] = "a person requests it, and its own cap lets tenants take turns",
        ["RelayPrimaryRepickJob"] = "one run at a time, as each walks a tenant's whole history of links",
        ["StandingBackfillJob"] = "these jobs share a cap of one run of their own",
        ["PumpModeSpanRefold"] = "it runs for the jobs of PumpModeSpanRefoldJob, which are in the group",
        ["LowDiskNoticeJob"] = "one row for the platform",
    };

    private static readonly Lazy<IReadOnlyList<(string Job, string? Group)>> ResumingAtOnce = new(() => [.. Resuming(RepoCompilation.Api)]);

    [Fact]
    public void A_job_that_resumes_at_once_is_in_the_group_of_the_backfills() =>
        ResumingAtOnce.Value.Where(job => !Apart.ContainsKey(job.Job) && job.Group != nameof(BackfillJobs))
            .Select(job => job.Job).Should().BeEmpty("it gives its ConcurrencyGroup and its MaxConcurrency as BackfillJobs has them");

    [Fact]
    public void Each_job_listed_apart_still_resumes_at_once() =>
        ResumingAtOnce.Value.Select(job => job.Job).Should().Contain(Apart.Keys);

    [Theory]
    [InlineData("class J : Job { public string ConcurrencyGroup => Nocturne.API.Services.Jobs.BackfillJobs.ConcurrencyGroup; JobOutcome R(JobRun run) => JobOutcome.Resume(null, run.StartedAt); }", "J:BackfillJobs")]
    [InlineData("class J : Job { JobOutcome R(JobRun run) => run.Cursor is null ? JobOutcome.Done : JobOutcome.Resume(null, run.StartedAt); }", "J:")]
    [InlineData("class J : Job { public string ConcurrencyGroup => \"mine\"; JobOutcome R(JobRun run) { var at = run.StartedAt; return JobOutcome.Resume(null, at); } }", "J:")]
    [InlineData("class B : Job { public string ConcurrencyGroup => Nocturne.API.Services.Jobs.BackfillJobs.ConcurrencyGroup; } class J : B { JobOutcome R(JobRun run) => JobOutcome.Resume(null, nextDueAt: run.StartedAt); }", "J:BackfillJobs")]
    [InlineData("class J : Job { JobOutcome R(JobRun run) => JobOutcome.Resume(null, run.StartedAt + TimeSpan.FromMinutes(1)); }", null)]
    public void The_guard_reads_when_a_job_resumes_and_its_group(string source, string? expected) =>
        Resuming(RepoCompilation.OfSnippets(
                ("", "global using Nocturne.Core.Contracts.Jobs; class Job { }"),
                ("", "namespace Nocturne.API.Services.Jobs { static class BackfillJobs { public const string ConcurrencyGroup = \"g\"; } }"),
                ("", source)))
            .Select(job => $"{job.Job}:{job.Group}").Should().Equal(expected is null ? [] : [expected]);

    private static IEnumerable<(string Job, string? Group)> Resuming(CSharpCompilation compilation)
    {
        var found = new Dictionary<string, string?>();
        foreach (var tree in compilation.SyntaxTrees.Where(tree => tree.GetText().ToString().Contains(nameof(JobOutcome.Resume))))
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.Bound(call) is not IMethodSymbol { Name: nameof(JobOutcome.Resume), ContainingType.Name: nameof(JobOutcome) } resume)
                    continue;

                var due = call.ArgumentList.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == resume.Parameters[1].Name)
                    ?? call.ArgumentList.Arguments[1];
                if (!IsStartOfTheRun(model, due.Expression))
                    continue;

                var job = model.GetEnclosingSymbol(call.SpanStart)!.ContainingType;
                found[job.Name] = GroupOf(compilation, job);
            }
        }

        return found.Select(job => (job.Key, job.Value));
    }

    private static bool IsStartOfTheRun(SemanticModel model, ExpressionSyntax due) => model.Bound(due) switch
    {
        IPropertySymbol { Name: nameof(JobRun.StartedAt), ContainingType.Name: nameof(JobRun) } => true,
        ILocalSymbol local => local.DeclaringSyntaxReferences.Single().GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: { } value }
            && IsStartOfTheRun(model, value),
        _ => false,
    };

    /// <summary>The type whose constant the job's concurrency group is, or null when it declares none so.</summary>
    private static string? GroupOf(CSharpCompilation compilation, INamedTypeSymbol job)
    {
        for (var type = job; type is not null; type = type.BaseType)
        {
            if (type.GetMembers(nameof(IScheduledJob.ConcurrencyGroup)).OfType<IPropertySymbol>().FirstOrDefault() is not { } group)
                continue;
            var declared = (PropertyDeclarationSyntax)group.DeclaringSyntaxReferences.Single().GetSyntax();
            return declared.ExpressionBody is { } body
                && compilation.GetSemanticModel(body.SyntaxTree).Bound(body.Expression) is IFieldSymbol { IsConst: true } constant
                ? constant.ContainingType.Name
                : null;
        }

        return null;
    }
}
