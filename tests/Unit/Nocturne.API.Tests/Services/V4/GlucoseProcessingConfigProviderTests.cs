using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

public class GlucoseProcessingConfigProviderTests
{
    private readonly Mock<ISettingsRepository> _settingsRepository;
    private readonly Mock<ILogger<GlucoseProcessingConfigProvider>> _logger = new();
    private readonly GlucoseProcessingConfigProvider _sut;
    private readonly SettableTenantAccessor _tenantAccessor = SettableTenantAccessor.Resolved(Guid.NewGuid());

    public GlucoseProcessingConfigProviderTests()
    {
        _settingsRepository = new Mock<ISettingsRepository>();
        _sut = new GlucoseProcessingConfigProvider(_settingsRepository.Object, _tenantAccessor, _logger.Object);
    }

    // --- SetPreferredProcessingAsync ---

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetPreferredProcessing_WhenNoExisting_CreatesNewSetting()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Settings?)null);

        await _sut.SetPreferredProcessingAsync(GlucoseProcessing.Smoothed);

        _settingsRepository.Verify(
            x => x.CreateSettingsAsync(
                It.Is<IEnumerable<Settings>>(s =>
                    s.Single().Key == "preferredGlucoseProcessing" &&
                    (string)s.Single().Value! == "Smoothed" &&
                    s.Single().IsActive),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync(It.IsAny<string>(), It.IsAny<Settings>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetPreferredProcessing_WhenExisting_UpdatesSetting()
    {
        var existing = new Settings { Id = "abc-123", Key = "preferredGlucoseProcessing", Value = "Unsmoothed" };
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        await _sut.SetPreferredProcessingAsync(GlucoseProcessing.Smoothed);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync("abc-123", It.Is<Settings>(s => (string)s.Value! == "Smoothed"), It.IsAny<CancellationToken>()),
            Times.Once);

        _settingsRepository.Verify(
            x => x.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetPreferredProcessing_WithNull_WhenExisting_UpdatesToNull()
    {
        var existing = new Settings { Id = "abc-123", Key = "preferredGlucoseProcessing", Value = "Smoothed" };
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        await _sut.SetPreferredProcessingAsync(null);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync("abc-123", It.Is<Settings>(s => s.Value == null), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetPreferredProcessing_WithNull_WhenNoExisting_DoesNotCreate()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Settings?)null);

        await _sut.SetPreferredProcessingAsync(null);

        _settingsRepository.Verify(
            x => x.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync(It.IsAny<string>(), It.IsAny<Settings>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // --- SetSourceDefaultsAsync ---

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetSourceDefaults_WhenNoExisting_CreatesNewSetting()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Settings?)null);

        var defaults = new List<GlucoseProcessingSourceDefault>
        {
            new() { Match = "Dexcom", Field = "device", Processing = GlucoseProcessing.Smoothed },
        };

        await _sut.SetSourceDefaultsAsync(defaults);

        _settingsRepository.Verify(
            x => x.CreateSettingsAsync(
                It.Is<IEnumerable<Settings>>(s =>
                    s.Single().Key == "glucoseProcessingSourceDefaults" &&
                    ((string)s.Single().Value!).Contains("\"match\":\"Dexcom\"") &&
                    ((string)s.Single().Value!).Contains("\"processing\":") &&
                    s.Single().IsActive),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetSourceDefaults_WhenExisting_UpdatesSetting()
    {
        var existing = new Settings { Id = "def-456", Key = "glucoseProcessingSourceDefaults", Value = "[]" };
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var defaults = new List<GlucoseProcessingSourceDefault>
        {
            new() { Match = "Libre", Field = "device", Processing = GlucoseProcessing.Unsmoothed },
        };

        await _sut.SetSourceDefaultsAsync(defaults);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync(
                "def-456",
                It.Is<Settings>(s => ((string)s.Value!).Contains("\"match\":\"Libre\"")),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _settingsRepository.Verify(
            x => x.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SetSourceDefaults_WithEmptyList_UpdatesToEmptyArray()
    {
        var existing = new Settings { Id = "ghi-789", Key = "glucoseProcessingSourceDefaults", Value = "[{\"match\":\"x\"}]" };
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        await _sut.SetSourceDefaultsAsync([]);

        _settingsRepository.Verify(
            x => x.UpdateSettingsAsync(
                "ghi-789",
                It.Is<Settings>(s => (string)s.Value! == "[]"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // --- Reads, once per scope ---

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSourceDefaults_ReadsTheSettingOncePerScope()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Key = "glucoseProcessingSourceDefaults", Value = "[]" });

        await _sut.GetSourceDefaultsAsync();
        await _sut.GetSourceDefaultsAsync();

        _settingsRepository.Verify(
            x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetPreferredProcessing_ReadsAnUnsetSettingOncePerScope()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Settings?)null);

        (await _sut.GetPreferredProcessingAsync()).Should().BeNull();
        (await _sut.GetPreferredProcessingAsync()).Should().BeNull();

        _settingsRepository.Verify(
            x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetPreferredProcessing_AfterTheScopeSwitchesTenant_ReadsThatTenantsSetting()
    {
        _settingsRepository
            .SetupSequence(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Key = "preferredGlucoseProcessing", Value = "Smoothed" })
            .ReturnsAsync(new Settings { Key = "preferredGlucoseProcessing", Value = "Unsmoothed" });

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Smoothed);
        _tenantAccessor.SetTenant(new TenantContext(Guid.NewGuid(), "other", "Other", true, false));

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Unsmoothed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetSourceDefaults_ACallerMutatingTheResult_DoesNotChangeTheCachedRules()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("glucoseProcessingSourceDefaults", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Key = "glucoseProcessingSourceDefaults", Value = "[]" });

        (await _sut.GetSourceDefaultsAsync()).Add(new GlucoseProcessingSourceDefault { Match = "xDrip", Field = "device", Processing = GlucoseProcessing.Smoothed });

        (await _sut.GetSourceDefaultsAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetPreferredProcessing_AfterASetInTheSameScope_ReturnsTheNewValue()
    {
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync("preferredGlucoseProcessing", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Id = "abc-123", Key = "preferredGlucoseProcessing", Value = "Unsmoothed" });

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Unsmoothed);
        await _sut.SetPreferredProcessingAsync(GlucoseProcessing.Smoothed);

        (await _sut.GetPreferredProcessingAsync()).Should().Be(GlucoseProcessing.Smoothed);
    }

    // --- Stored forms, as the repository returns them ---

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("""[{"match":"xDrip","field":"app","processing":"Smoothed"}]""")]
    [InlineData(""" "[{\"match\":\"xDrip\",\"field\":\"app\",\"processing\":\"Smoothed\"}]" """)]
    public async Task GetSourceDefaults_ReadsAListAndAStringThatHoldsOne(string stored)
    {
        StoreSourceDefaults(stored);

        var rule = (await _sut.GetSourceDefaultsAsync()).Should().ContainSingle().Subject;

        rule.Match.Should().Be("xDrip");
        rule.Field.Should().Be("app");
        rule.Processing.Should().Be(GlucoseProcessing.Smoothed);
        VerifyWarnings(Times.Never());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("\"[]\"")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public async Task GetSourceDefaults_WithNoStoredRules_IsEmptyWithoutAWarning(string stored)
    {
        StoreSourceDefaults(stored);

        (await _sut.GetSourceDefaultsAsync()).Should().BeEmpty();

        VerifyWarnings(Times.Never());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("\"not a list\"")]
    [InlineData("{}")]
    [InlineData("5")]
    [InlineData("""[{"match":"xDrip"}]""")]
    [InlineData("""[{"match":"xDrip","field":"app","processing":"Other"}]""")]
    [InlineData("\"\\ud800\"")]
    public async Task GetSourceDefaults_WithAnUnreadableValue_IsEmptyWithOneWarning(string stored)
    {
        StoreSourceDefaults(stored);

        (await _sut.GetSourceDefaultsAsync()).Should().BeEmpty();
        (await _sut.GetSourceDefaultsAsync()).Should().BeEmpty();

        VerifyWarnings(Times.Once());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("\"Smoothed\"", GlucoseProcessing.Smoothed, 0)]
    [InlineData("null", null, 0)]
    [InlineData("\"Other\"", null, 1)]
    [InlineData("\"5\"", null, 1)]
    [InlineData("5", null, 1)]
    [InlineData("{}", null, 1)]
    [InlineData("\"\\ud800\"", null, 1)]
    public async Task GetPreferredProcessing_ReadsTheStoredFormAndCountsAnyOtherAsUnsetWithOneWarning(
        string stored, GlucoseProcessing? expected, int warnings)
    {
        Store("preferredGlucoseProcessing", stored);

        (await _sut.GetPreferredProcessingAsync()).Should().Be(expected);
        (await _sut.GetPreferredProcessingAsync()).Should().Be(expected);

        VerifyWarnings(Times.Exactly(warnings));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("5")]
    [InlineData("\"5\"")]
    public async Task GetSourceDefaults_DropsARuleWhoseProcessingIsAnUndefinedNumberAndKeepsTheRest(string processing)
    {
        StoreSourceDefaults($$"""
            [null,{"match":"Juggluco","field":"app","processing":{{processing}}},{"match":"xDrip","field":"app","processing":"Smoothed"}]
            """);

        (await _sut.GetSourceDefaultsAsync()).OfType<GlucoseProcessingSourceDefault>().Select(rule => rule.Match).Should().Equal("xDrip");
        VerifyWarnings(Times.Once());
    }

    private void StoreSourceDefaults(string stored) => Store("glucoseProcessingSourceDefaults", stored);

    private void Store(string key, string stored) =>
        _settingsRepository
            .Setup(x => x.GetSettingsByKeyAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Key = key, Value = JsonSerializer.Deserialize<object>(stored) });

    private void VerifyWarnings(Times times) =>
        _logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);
}
