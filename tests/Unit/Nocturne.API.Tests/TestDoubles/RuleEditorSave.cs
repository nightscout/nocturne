using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// The owner's save from the rule editor, as <c>AlertRulesController.UpdateRule</c> makes it: in its
/// own transaction, under the tenant's relation lock, a whole write of what the owner's form holds.
/// </summary>
internal sealed class RuleEditorSave
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    private RuleEditorSave(Task saved, bool waited)
    {
        Saved = saved;
        Waited = waited;
    }

    /// <summary>Completes when the save has committed.</summary>
    public Task Saved { get; }

    /// <summary>Whether the save was still waiting for the relation lock a second after it started.</summary>
    public bool Waited { get; }

    /// <summary>
    /// Starts the save of <paramref name="write"/> to <paramref name="rule"/> and gives it a second,
    /// so a caller that holds the relation lock goes on while the save waits for it.
    /// </summary>
    public static RuleEditorSave Start(INocturneDbContextFactory contexts, Guid rule, AlertRuleWrite write)
    {
        var saved = Task.Run(async () =>
        {
            await using var unit = await DbUnitOfWork.OpenAsync(contexts, CancellationToken.None);
            await unit.CommitAsync(async token =>
            {
                var rules = new AlertRuleRepository(unit, TimeProvider.System);
                await rules.LockRelationsAsync(token);
                await rules.UpdateAsync(rule, write, token);
                await unit.Context.SaveChangesAsync(token);
            });
        });
        return new RuleEditorSave(saved, !saved.Wait(Patience));
    }
}
