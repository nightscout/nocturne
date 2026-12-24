using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers;

/// <summary>The generated clients take these enums from the two endpoints alone.</summary>
[Trait("Category", "Unit")]
public class MetadataControllerClientVocabularyTests
{
    [Fact]
    public void The_OAuth_vocabulary_offers_every_code_grant_type_and_hint()
    {
        var metadata = new MetadataController().GetOAuthVocabulary()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<OAuthVocabularyMetadata>().Subject;

        metadata.ErrorCodes.Should().Equal(Enum.GetValues<OAuthErrorCode>());
        metadata.GrantTypes.Should().Equal(Enum.GetValues<OAuthTokenGrantType>());
        metadata.TokenTypeHints.Should().Equal(Enum.GetValues<OAuthTokenTypeHint>());
    }

    [Fact]
    public void The_hub_events_offer_every_event() =>
        new MetadataController().GetHubEvents()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<HubEventsMetadata>()
            .Which.Events.Should().Equal(Enum.GetValues<HubEvent>());
}
