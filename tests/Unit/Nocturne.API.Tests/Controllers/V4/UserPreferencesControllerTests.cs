using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// Unit coverage for <see cref="UserPreferencesController"/> — the per-user display-preferences
/// store that fixes cross-device drift (nocturne#520). Focuses on the request wiring: partial
/// merge over the stored blob, validation, defaults when unset, and the unauthenticated gate.
/// </summary>
[Trait("Category", "Unit")]
public class UserPreferencesControllerTests
{
    private static readonly Guid SubjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task GetPreferences_returnsEmptyDefaults_whenNothingStored()
    {
        var (controller, _) = NewController();

        var result = await controller.GetPreferences();

        var value = OkValue(result);
        value.Preferences.Should().NotBeNull();
        value.Preferences.GlucoseUnits.Should().BeNull();
    }

    [Fact]
    public async Task UpdatePreferences_persists_andGetReturnsIt()
    {
        var (controller, options) = NewController();

        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { GlucoseUnits = "mmol" },
        });

        var value = OkValue(await controller.GetPreferences());
        value.Preferences.GlucoseUnits.Should().Be("mmol");

        // And it is actually written to the subject row as a jsonb blob.
        await using var db = new NocturneDbContext(options);
        (await db.Subjects.FirstAsync(s => s.Id == SubjectId)).Preferences.Should().Contain("mmol");
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void SupportedLanguages_areTheCodesOfSupportedLocalesJson()
    {
        var path = Path.Combine(RepoTree.Root, "src", "Web", "packages", "locales", "supportedLocales.json");
        var codes = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));

        codes.Should().NotBeNullOrEmpty();
        UserPreferencesController.SupportedLanguages.Should().BeEquivalentTo(codes);
    }

    [Fact]
    public void ParseSupportedLanguages_throwsWhenTheResourceIsMissing()
    {
        FluentActions.Invoking(() => UserPreferencesController.ParseSupportedLanguages(null))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ParseSupportedLanguages_throwsWhenTheResourceListsNoLanguages()
    {
        using var stream = new MemoryStream("[]"u8.ToArray());

        FluentActions.Invoking(() => UserPreferencesController.ParseSupportedLanguages(stream))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ParseSupportedLanguages_readsCodesCaseInsensitively()
    {
        using var stream = new MemoryStream("[\"en\",\"cs\"]"u8.ToArray());

        UserPreferencesController.ParseSupportedLanguages(stream).Should().Contain("CS").And.HaveCount(2);
    }

    [Fact]
    public async Task UpdatePreferences_rejectsALanguageTheWebAppDoesNotOffer_listingTheOnesItDoes()
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            PreferredLanguage = "xx",
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Detail.Should().Contain("'xx' is not supported").And.Contain("cs");
    }

    [Fact]
    public async Task UpdatePreferences_quotesALongLanguageWithinTheBound()
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            PreferredLanguage = new string('x', 500),
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Detail.Should().StartWith($"Language '{new string('x', 61)}...' is not supported. Supported languages: ").And.Contain(", ");
    }

    [Fact]
    public async Task UpdatePreferences_acceptsCzechLanguage()
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            PreferredLanguage = "cs",
        });

        OkValue(result).PreferredLanguage.Should().Be("cs");
        OkValue(await controller.GetPreferences()).PreferredLanguage.Should().Be("cs");
    }

    [Fact]
    public async Task UpdatePreferences_mergesPartial_withoutClobberingUnsetFields()
    {
        var (controller, _) = NewController();

        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { GlucoseUnits = "mmol", TimeFormat = "24" },
        });

        // Second PATCH only touches the theme — units and time format must survive.
        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { ColorTheme = "trio" },
        });

        var value = OkValue(await controller.GetPreferences());
        value.Preferences.GlucoseUnits.Should().Be("mmol");
        value.Preferences.TimeFormat.Should().Be("24");
        value.Preferences.ColorTheme.Should().Be("trio");
    }

    [Fact]
    public async Task UpdatePreferences_rejectsInvalidUnits()
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { GlucoseUnits = "mgdl" },
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Detail.Should().StartWith("glucoseUnits: 'mgdl' is not allowed.");
    }

    [Fact]
    public async Task UpdatePreferences_persistsRegionFormat()
    {
        var (controller, _) = NewController();

        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { RegionFormat = "en-GB" },
        });

        OkValue(await controller.GetPreferences()).Preferences.RegionFormat.Should().Be("en-GB");
    }

    [Fact]
    public async Task UpdatePreferences_clearsRegionFormat_backToFollowingTheLanguage()
    {
        var (controller, _) = NewController();

        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { RegionFormat = "de-DE" },
        });

        // Empty string is the "match my language" choice, and unlike null it must
        // survive the merge — otherwise the setting could never be undone.
        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { RegionFormat = "" },
        });

        OkValue(await controller.GetPreferences()).Preferences.RegionFormat.Should().Be("");
    }

    [Fact]
    public async Task UpdatePreferences_rejectsUnknownRegionFormat()
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { RegionFormat = "en-XX" },
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Detail.Should().StartWith("regionFormat: 'en-XX' is not allowed.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(300)]
    [InlineData(-1)]
    public async Task UpdatePreferences_rejectsPredictionMinutesTheDashboardDoesNotOffer(int minutes)
    {
        var (controller, _) = NewController();

        var result = await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { Prediction = new PredictionPreferences { Minutes = minutes } },
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Detail.Should().Be("prediction.minutes: must be one of 15, 30, 60, 120, 180, 240");
    }

    [Theory]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(180)]
    [InlineData(240)]
    public async Task UpdatePreferences_persistsEachOfferedPredictionMinutes(int minutes)
    {
        var (controller, _) = NewController();

        await controller.UpdatePreferences(new UpdateUserPreferencesRequest
        {
            Preferences = new UserDisplayPreferences { Prediction = new PredictionPreferences { Minutes = minutes } },
        });

        OkValue(await controller.GetPreferences()).Preferences.Prediction!.Minutes.Should().Be(minutes);
    }

    [Fact]
    public async Task GetPreferences_unauthenticated_returns401()
    {
        var (controller, _) = NewController(authenticated: false);

        var result = await controller.GetPreferences();

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    // ----- helpers -----

    private static (UserPreferencesController Controller, DbContextOptions<NocturneDbContext> Options) NewController(
        bool authenticated = true)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        using (var seed = new NocturneDbContext(options))
        {
            seed.Subjects.Add(new SubjectEntity { Id = SubjectId, Name = "Test" });
            seed.SaveChanges();
        }

        var dbContext = new NocturneDbContext(options);
        var controller = new UserPreferencesController(new SubjectRepository(dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System), NullLogger<UserPreferencesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = HttpContextWith(authenticated) },
        };
        return (controller, options);
    }

    private static DefaultHttpContext HttpContextWith(bool authenticated)
    {
        var context = new DefaultHttpContext();
        if (authenticated)
        {
            context.Items["AuthContext"] = new AuthContext
            {
                IsAuthenticated = true,
                SubjectId = SubjectId,
            };
        }
        return context;
    }

    private static UserPreferencesResponse OkValue(ActionResult<UserPreferencesResponse> result)
    {
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        return ok.Value.Should().BeAssignableTo<UserPreferencesResponse>().Subject;
    }
}
