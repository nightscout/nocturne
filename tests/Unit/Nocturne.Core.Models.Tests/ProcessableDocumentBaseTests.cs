using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ProcessableDocumentBaseTests
{
    public static TheoryData<ProcessableDocumentBase> PulledDocuments => new()
    {
        new Entry { PulledFromNightscout = true },
        new Treatment { PulledFromNightscout = true },
    };

    [Theory]
    [MemberData(nameof(PulledDocuments))]
    public void ThePullMarkIsNeverOnTheWire(ProcessableDocumentBase document)
    {
        using var wire = JsonSerializer.SerializeToDocument(document, document.GetType());

        wire.RootElement.EnumerateObject().Select(p => p.Name)
            .Should().NotContain(name => name.Contains("pulled", StringComparison.OrdinalIgnoreCase));
    }
}
