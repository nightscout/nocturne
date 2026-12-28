using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class PumpSuspensionFoldReadTests
{
    [Fact]
    public async Task ReadSpansAsync_ReadsPastTheClamp()
    {
        var stored = new StateSpan
        {
            Id = "stored",
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            OriginalId = "key",
        };
        var service = new Mock<IStateSpanService>();
        service.BacksWith([stored]);
        var spans = new SpanState([]);

        await PumpSuspensionFold.ReadSpansAsync(service.Object, spans, ["key"], [], [], default);

        service.Invocations.Select(i => i.Method.Name)
            .Should().Equal(nameof(IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync));
        spans[StateSpanCategory.PumpMode].Should().ContainSingle().Which.Id.Should().Be("stored");
    }
}
