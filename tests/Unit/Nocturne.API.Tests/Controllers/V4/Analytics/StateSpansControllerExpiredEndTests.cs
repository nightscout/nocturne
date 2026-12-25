using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// A v4 write of a pump suspension can neither set nor remove the mark that it expired
/// (<see cref="StateSpanMetadataExtensions.ExpiredEndKey"/>), whatever metadata it sends.
/// </summary>
[Trait("Category", "Unit")]
public class StateSpansControllerExpiredEndTests
{
    private const string Key = StateSpanMetadataExtensions.ExpiredEndKey;
    private const long Mark = 1_767_434_400_000;

    private readonly Mock<IStateSpanService> _service = new();
    private StateSpan? _written;

    public StateSpansControllerExpiredEndTests()
    {
        _service.Setup(s => s.UpsertStateSpanAsync(
                It.IsAny<StateSpan>(), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => _written = span)
            .ReturnsAsync((StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => span);
        _service.Setup(s => s.UpdateStateSpanAsync("s1", It.IsAny<StateSpan>(), It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((string _, StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => _written = span)
            .ReturnsAsync((string _, StateSpan span, IReadOnlySet<StateSpanCategory> _, WriteOrigin _, CancellationToken _) => span);
    }

    private void Stored(string id, bool marked) =>
        _service.Setup(s => s.GetStateSpanByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StateSpan
            {
                Id = id,
                Category = StateSpanCategory.PumpMode,
                State = nameof(PumpModeState.Suspended),
                StartTimestamp = Mark.ToUtcDateTime().AddDays(-1),
                EndTimestamp = Mark.ToUtcDateTime(),
                Metadata = marked ? new() { [Key] = Mark, ["note"] = "old" } : null,
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_WithMetadata_KeepsTheStoredMark(bool sendsAnotherMark)
    {
        Stored("s1", marked: true);
        var sent = new Dictionary<string, object> { ["note"] = "new" };
        if (sendsAnotherMark)
            sent[Key] = 5L;

        await Controller().UpdateStateSpan("s1", new UpdateStateSpanRequest { Metadata = sent });

        _written!.Metadata.Should().BeEquivalentTo(new Dictionary<string, object> { ["note"] = "new", [Key] = Mark });
        _written!.EndedByExpiry().Should().BeTrue();
    }

    [Fact]
    public async Task Update_WithNoMetadata_KeepsTheStoredMetadata()
    {
        Stored("s1", marked: true);

        await Controller().UpdateStateSpan("s1", new UpdateStateSpanRequest { State = nameof(PumpModeState.Suspended) });

        _written!.EndedByExpiry().Should().BeTrue();
        _written!.Metadata.Should().Contain("note", "old");
    }

    [Fact]
    public async Task Update_WithAMark_OfASpanThatHasNone_WritesNone()
    {
        Stored("s1", marked: false);

        await Controller().UpdateStateSpan("s1", new UpdateStateSpanRequest { Metadata = new() { [Key] = Mark } });

        _written!.EndedByExpiry().Should().BeFalse();
        _written!.Metadata.Should().NotContainKey(Key);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("pump-suspended:1", true)]
    public async Task Create_TakesTheMarkFromTheStoredSpanOnly(string? originalId, bool marked)
    {
        Stored("pump-suspended:1", marked: true);

        await Controller().CreateStateSpan(new CreateStateSpanRequest
        {
            Category = StateSpanCategory.PumpMode,
            State = nameof(PumpModeState.Suspended),
            StartMills = Mark - 1000,
            EndMills = Mark,
            OriginalId = originalId,
            Metadata = new() { [Key] = Mark, ["note"] = "new" },
        });

        _written!.EndedByExpiry().Should().Be(marked);
        _written!.Metadata.Should().Contain("note", "new");
    }

    private StateSpansController Controller()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.TreatmentsReadWrite, Scope.DevicesReadWrite };
        return new StateSpansController(_service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
