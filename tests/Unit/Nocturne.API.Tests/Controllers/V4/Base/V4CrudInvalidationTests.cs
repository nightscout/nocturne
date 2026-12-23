using FluentAssertions;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Base;

/// <summary>
/// No page renders the list reads with the arguments a generated command refreshes them with, so a
/// delete declaring them would pay two API reads that refresh nothing. A call site
/// refreshes its own query (<c>refresh()</c> or the realtime store). Without a declared
/// <c>Invalidates</c> the server never calls <c>requested()</c>, so <c>.updates(...)</c> on this
/// command does nothing.
/// </summary>
[Trait("Category", "Unit")]
public class V4CrudInvalidationTests
{
    [Fact]
    public void Deleting_DeclaresNoBlanketRefresh()
    {
        var command = RemoteAttributes.Command(
            typeof(V4CrudControllerBase<,,,>), nameof(V4CrudControllerBase<,,,>.Delete));

        command.Invalidates.Should().BeNullOrEmpty();
    }
}
