using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V1;

/// <summary>
/// Parity tests for /api/v1/profile endpoints.
/// Covers: GET, POST, GET/current, GET/{spec}
/// </summary>
[Collection(ParityShards.Two)]
public class ProfileParityTests : ParityTestBase
{
    public ProfileParityTests(ParityTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    /// <summary>
    /// Override comparison options to ignore timeAsSeconds field.
    /// Nocturne calculates this value while Nightscout returns null.
    /// The value is correctly computed so this is acceptable for parity.
    /// </summary>
    protected override ComparisonOptions GetComparisonOptions()
    {
        return ComparisonOptions.Default.WithIgnoredFields("timeAsSeconds");
    }

    #region Data Seeding

    /// <summary>
    /// Leaves out the typed profile's unset fields, as a real uploader does. Written as explicit
    /// nulls, Nightscout would store and echo them, and the comparison would test the serializer.
    /// </summary>
    private static readonly JsonSerializerOptions NightscoutSeedOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private async Task SeedProfileAsync(Profile profile)
    {
        // Convert to Nightscout format
        var nsProfile = new
        {
            defaultProfile = profile.DefaultProfile,
            startDate = profile.StartDate,
            mills = profile.Mills,
            units = profile.Units,
            store = profile.Store
        };

        var nsResponse = await NightscoutClient.PostAsJsonAsync("/api/v1/profile", nsProfile, NightscoutSeedOptions);
        nsResponse.EnsureSuccessStatusCode();

        var nocResponse = await NocturneClient.PostAsJsonAsync("/api/v1/profile", profile);
        nocResponse.EnsureSuccessStatusCode();
    }

    #endregion

    #region GET /api/v1/profile

    [Fact]
    public async Task GetProfile_Empty_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v1/profile");
    }

    [Fact]
    public async Task GetProfile_WithData_ReturnsSameShape()
    {
        var profile = TestDataFactory.CreateProfile();
        await SeedProfileAsync(profile);

        await AssertGetParityAsync("/api/v1/profile");
    }

    [Fact]
    public async Task GetProfile_MultipleProfiles_ReturnsSameShape()
    {
        // Distinct start dates: both servers list newest first, and neither orders a tie.
        var profile1 = TestDataFactory.CreateProfile(defaultProfile: "Day");
        var profile2 = TestDataFactory.CreateProfile(
            defaultProfile: "Night", timestamp: TestTimeProvider.GetTestTime(minutesOffset: 1));

        await SeedProfileAsync(profile1);
        await SeedProfileAsync(profile2);

        await AssertGetParityAsync("/api/v1/profile");
    }

    [Fact]
    public async Task GetProfile_ZeroCount_ReturnsSameShape()
    {
        var profile1 = TestDataFactory.CreateProfile(defaultProfile: "Day");
        var profile2 = TestDataFactory.CreateProfile(
            defaultProfile: "Night", timestamp: TestTimeProvider.GetTestTime(minutesOffset: 1));

        await SeedProfileAsync(profile1);
        await SeedProfileAsync(profile2);

        await AssertGetParityAsync("/api/v1/profile?count=0");
    }

    #endregion

    #region GET /api/v1/profile/current

    [Fact]
    public async Task GetProfileCurrent_Empty_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v1/profile/current");
    }

    [Fact]
    public async Task GetProfileCurrent_WithData_ReturnsSameShape()
    {
        var profile = TestDataFactory.CreateProfile();
        await SeedProfileAsync(profile);

        await AssertGetParityAsync("/api/v1/profile/current");
    }

    /// <summary>
    /// Nightscout stores a profile as uploaded (<c>lib/server/profile.js</c> <c>create</c> inserts the
    /// body) and serves it back as stored, so a store uploaded without <c>dia</c> reads back without it.
    /// </summary>
    [Fact]
    public async Task GetProfileCurrent_UploadedWithoutDia_ReadsBackWithoutIt()
    {
        var profile = TestDataFactory.CreateProfile();
        var body = JsonSerializer.SerializeToNode(new
        {
            defaultProfile = profile.DefaultProfile,
            startDate = profile.StartDate,
            mills = profile.Mills,
            units = profile.Units,
            store = profile.Store,
        }, NightscoutSeedOptions)!;
        foreach (var (_, store) in body["store"]!.AsObject())
            store!.AsObject().Remove("dia");

        (await NightscoutClient.PostAsJsonAsync("/api/v1/profile", body)).EnsureSuccessStatusCode();
        (await NocturneClient.PostAsJsonAsync("/api/v1/profile", body)).EnsureSuccessStatusCode();

        await AssertGetParityAsync("/api/v1/profile/current");
        await AssertGetParityAsync("/api/v1/profile");
    }

    /// <summary>As <see cref="GetProfileCurrent_UploadedWithoutDia_ReadsBackWithoutIt"/>, for <c>carbs_hr</c>.</summary>
    [Fact]
    public async Task GetProfileCurrent_UploadedWithoutCarbsHr_ReadsBackWithoutIt()
    {
        var profile = TestDataFactory.CreateProfile();
        var body = JsonSerializer.SerializeToNode(new
        {
            defaultProfile = profile.DefaultProfile,
            startDate = profile.StartDate,
            mills = profile.Mills,
            units = profile.Units,
            store = profile.Store,
        }, NightscoutSeedOptions)!;
        foreach (var (_, store) in body["store"]!.AsObject())
            store!.AsObject().Remove("carbs_hr");

        (await NightscoutClient.PostAsJsonAsync("/api/v1/profile", body)).EnsureSuccessStatusCode();
        (await NocturneClient.PostAsJsonAsync("/api/v1/profile", body)).EnsureSuccessStatusCode();

        await AssertGetParityAsync("/api/v1/profile/current");
        await AssertGetParityAsync("/api/v1/profile");
    }

    #endregion

    #region POST /api/v1/profile

    [Fact]
    public async Task PostProfile_Simple_ReturnsSameShape()
    {
        var profile = new
        {
            defaultProfile = "Test Profile",
            startDate = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            mills = TestTimeProvider.GetTestTime().ToUnixTimeMilliseconds(),
            units = "mg/dL",
            store = new Dictionary<string, object>
            {
                ["Test Profile"] = new
                {
                    dia = 3.0,
                    carbs_hr = 20,
                    delay = 20,
                    timezone = "UTC",
                    units = "mg/dL",
                    basal = new[]
                    {
                        new { time = "00:00", value = 0.5 }
                    },
                    carbratio = new[]
                    {
                        new { time = "00:00", value = 15.0 }
                    },
                    sens = new[]
                    {
                        new { time = "00:00", value = 100.0 }
                    },
                    target_low = new[]
                    {
                        new { time = "00:00", value = 100.0 }
                    },
                    target_high = new[]
                    {
                        new { time = "00:00", value = 180.0 }
                    }
                }
            }
        };

        await AssertPostParityAsync("/api/v1/profile", profile);
    }

    [Fact]
    public async Task PostProfile_WithMultipleTimePeriods_ReturnsSameShape()
    {
        var profile = new
        {
            defaultProfile = "Complex Profile",
            startDate = TestTimeProvider.GetTestTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            mills = TestTimeProvider.GetTestTime().ToUnixTimeMilliseconds(),
            units = "mg/dL",
            store = new Dictionary<string, object>
            {
                ["Complex Profile"] = new
                {
                    dia = 4.0,
                    carbs_hr = 25,
                    delay = 20,
                    timezone = "America/New_York",
                    units = "mg/dL",
                    basal = new[]
                    {
                        new { time = "00:00", value = 0.5 },
                        new { time = "06:00", value = 0.7 },
                        new { time = "09:00", value = 0.8 },
                        new { time = "21:00", value = 0.6 }
                    },
                    carbratio = new[]
                    {
                        new { time = "00:00", value = 18.0 },
                        new { time = "07:00", value = 12.0 },
                        new { time = "12:00", value = 15.0 },
                        new { time = "18:00", value = 18.0 }
                    },
                    sens = new[]
                    {
                        new { time = "00:00", value = 100.0 },
                        new { time = "06:00", value = 95.0 },
                        new { time = "09:00", value = 100.0 },
                        new { time = "17:00", value = 110.0 }
                    },
                    target_low = new[]
                    {
                        new { time = "00:00", value = 90.0 },
                        new { time = "06:00", value = 100.0 }
                    },
                    target_high = new[]
                    {
                        new { time = "00:00", value = 160.0 },
                        new { time = "06:00", value = 140.0 }
                    }
                }
            }
        };

        await AssertPostParityAsync("/api/v1/profile", profile);
    }

    #endregion

    #region Error Cases

    [Fact]
    public async Task GetProfile_NonExistentId_ReturnsSameShape()
    {
        await AssertGetParityAsync("/api/v1/profile/nonexistent123");
    }

    #endregion
}
