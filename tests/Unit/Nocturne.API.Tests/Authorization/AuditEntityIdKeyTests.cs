using Nocturne.API.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// <see cref="AuditEntityIdKey"/>: the value audit rows already hold for a clock face, which a change to
/// the derivation would orphan.
/// </summary>
[Trait("Category", "Unit")]
public class AuditEntityIdKeyTests
{
    private static readonly AuditEntityIdKey Key = new("an-instance-key-of-at-least-32-characters"u8);

    private static readonly Guid FaceId = Guid.Parse("0196f5a2-7c3e-7b10-8d4f-2a9e6c1b3d58");

    [Fact]
    public void A_fixed_instance_key_and_id_give_a_fixed_value()
    {
        Key.Of("ClockFace", FaceId).Should().Be(Guid.Parse("8ff5110e-55c4-cb7a-d45c-b9abb8f8481b"));
    }

    [Fact]
    public void Two_entity_types_give_one_id_different_values()
    {
        Key.Of("ClockFace", FaceId).Should().NotBe(Key.Of("OAuthGrant", FaceId));
    }

    [Fact]
    public void Two_instance_keys_give_one_id_different_values()
    {
        new AuditEntityIdKey("another-instance-key-of-32-characters"u8).Of("ClockFace", FaceId)
            .Should().NotBe(Key.Of("ClockFace", FaceId));
    }

    [Fact]
    public void An_empty_instance_key_is_refused()
    {
        var create = () => new AuditEntityIdKey([]);

        create.Should().Throw<ArgumentException>();
    }
}
