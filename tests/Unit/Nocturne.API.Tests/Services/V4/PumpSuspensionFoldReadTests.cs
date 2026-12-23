using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class PumpSuspensionFoldReadTests
{
    [Theory]
    [InlineData(false, nameof(IStateSpanService.GetStateSpansKeyedOrEndingAsync))]
    [InlineData(true, nameof(IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync))]
    public async Task ReadSpansAsync_ReadsPastTheClampOnlyWhenAsked(bool pastClamp, string read)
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

        await PumpSuspensionFold.ReadSpansAsync(service.Object, spans, ["key"], [], [], default, pastClamp);

        service.Invocations.Select(i => i.Method.Name).Should().Equal(read);
        spans[StateSpanCategory.PumpMode].Should().ContainSingle().Which.Id.Should().Be("stored");
    }
}
