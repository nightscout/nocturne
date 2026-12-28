using FluentAssertions;
using Moq;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class GlucoseProcessingConfigProviderTests
{
    private readonly Mock<IGlucoseProcessingSettingsRepository> _repository = new();
    private readonly SettableTenantAccessor _tenantAccessor = SettableTenantAccessor.Resolved(Guid.NewGuid());
    private readonly GlucoseProcessingConfigProvider _sut;

    public GlucoseProcessingConfigProviderTests() =>
        _sut = new GlucoseProcessingConfigProvider(_repository.Object, _tenantAccessor);

    private static GlucoseProcessingSettings Stored(GlucoseProcessing? preferred, params string[] matches) =>
        new(preferred, [.. matches.Select(match =>
            new GlucoseProcessingSourceDefault { Match = match, Field = "device", Processing = GlucoseProcessing.Smoothed })]);

    [Fact]
    public async Task BothValuesAreReadTogetherOncePerScope()
    {
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored(GlucoseProcessing.Unsmoothed, "xDrip"));

        for (var i = 0; i < 2; i++)
        {
            (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Unsmoothed);
            (await _sut.GetSourceDefaultsAsync()).Select(rule => rule.Match).Should().Equal("xDrip");
        }

        _repository.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AfterTheScopeSwitchesTenant_ReadsThatTenantsSettings()
    {
        _repository.SetupSequence(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored(GlucoseProcessing.Smoothed, "xDrip"))
            .ReturnsAsync(Stored(GlucoseProcessing.Unsmoothed, "Juggluco"));

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Smoothed);
        _tenantAccessor.SetTenant(new TenantContext(Guid.NewGuid(), "other", "Other", true, false));

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Unsmoothed);
        (await _sut.GetSourceDefaultsAsync()).Select(rule => rule.Match).Should().Equal("Juggluco");
    }

    [Fact]
    public async Task ACallerMutatingTheRules_DoesNotChangeTheCachedOnes()
    {
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Stored(null));

        (await _sut.GetSourceDefaultsAsync()).Add(
            new GlucoseProcessingSourceDefault { Match = "xDrip", Field = "device", Processing = GlucoseProcessing.Smoothed });

        (await _sut.GetSourceDefaultsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task EachSaveInTheSameScope_IsStoredAndReadBack()
    {
        var stored = Stored(null);
        _repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => stored);
        _repository.Setup(r => r.SavePreferredAsync(It.IsAny<GlucoseProcessing?>(), It.IsAny<CancellationToken>()))
            .Callback((GlucoseProcessing? preferred, CancellationToken _) => stored = stored with { Preferred = preferred })
            .Returns(Task.CompletedTask);
        _repository.Setup(r => r.SaveSourceDefaultsAsync(It.IsAny<IReadOnlyList<GlucoseProcessingSourceDefault>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<GlucoseProcessingSourceDefault> rules, CancellationToken _) => stored = stored with { SourceDefaults = rules })
            .Returns(Task.CompletedTask);
        (await _sut.GetPreferredProcessingAsync()).Should().BeNull();

        await _sut.SetPreferredProcessingAsync(GlucoseProcessing.Smoothed);
        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Smoothed);

        await _sut.SetSourceDefaultsAsync([.. Stored(null, "Libre").SourceDefaults]);
        (await _sut.GetSourceDefaultsAsync()).Select(rule => rule.Match).Should().Equal("Libre");
        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Smoothed);
    }
}
