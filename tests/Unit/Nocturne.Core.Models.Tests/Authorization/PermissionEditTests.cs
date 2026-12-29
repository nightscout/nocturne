using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

public class PermissionEditTests
{
    /// <summary>Each list names its permissions with spaces: what is stored, what the editor saw, what they want, what is left.</summary>
    [Theory]
    [InlineData("food.read", "food.read glucose.read", "food.read glucose.read reports.read", "food.read reports.read")]
    [InlineData("food.read reports.read", "food.read", "food.read glucose.read", "food.read reports.read glucose.read")]
    [InlineData("glucose.read glucose.readwrite food.read", "glucose.read food.read", "food.read", "food.read")]
    [InlineData("audit.read audit.manage", "audit.read food.read", "food.read", "")]
    [InlineData("food.read", "food.read glucose.read", "food.read glucose.read glucose.readwrite", "food.read glucose.read glucose.readwrite")]
    [InlineData("glucose.readwrite", "glucose.read glucose.readwrite", "glucose.read", "glucose.read")]
    [InlineData("food.read", "food.read glucose.read glucose.readwrite", "food.read glucose.read", "food.read")]
    [InlineData("glucose.read glucose.readwrite", "", "glucose.read", "glucose.read glucose.readwrite")]
    [InlineData("connectors.read tenant.settings", "connectors.read", "", "tenant.settings")]
    [InlineData("glucose.read *", "glucose.read", "", "*")]
    [InlineData("glucose.readwrite food.read", "glucose.read glucose.readwrite", "glucose.readwrite", "glucose.readwrite food.read")]
    public void An_edit_leaves_what_the_editor_changed_on_what_is_stored(string stored, string seen, string wanted, string left) =>
        PermissionEdit.Onto(List(stored), List(seen), List(wanted)).Should().BeEquivalentTo(List(left));

    private static string[] List(string permissions) => permissions.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
