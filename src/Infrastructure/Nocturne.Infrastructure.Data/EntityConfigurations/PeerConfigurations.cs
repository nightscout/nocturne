using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.EntityConfigurations;

internal sealed class PeerSigningKeyEntityConfiguration : IEntityTypeConfiguration<PeerSigningKeyEntity>
{
    public void Configure(EntityTypeBuilder<PeerSigningKeyEntity> entity)
    {
        entity
            .HasIndex(k => k.Sequence)
            .HasDatabaseName("ux_peer_signing_keys_sequence")
            .IsUnique();

        entity
            .HasIndex(k => k.KeyId)
            .HasDatabaseName("ux_peer_signing_keys_key_id")
            .IsUnique();
    }
}

internal sealed class PeerEntityConfiguration : IEntityTypeConfiguration<PeerEntity>
{
    public void Configure(EntityTypeBuilder<PeerEntity> entity)
    {
        entity
            .HasIndex(p => p.Address)
            .HasDatabaseName("ux_peers_address")
            .IsUnique();

        entity
            .Property(p => p.SuspensionReason)
            .HasConversion<string>();

        entity
            .HasMany(p => p.Keys)
            .WithOne(k => k.Peer)
            .HasForeignKey(k => k.PeerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class PeerKeyEntityConfiguration : IEntityTypeConfiguration<PeerKeyEntity>
{
    public void Configure(EntityTypeBuilder<PeerKeyEntity> entity)
    {
        entity
            .HasIndex(k => new { k.PeerId, k.KeyId })
            .HasDatabaseName("ux_peer_keys_peer_key_id")
            .IsUnique();
    }
}

internal sealed class PeerAddressRuleEntityConfiguration : IEntityTypeConfiguration<PeerAddressRuleEntity>
{
    public void Configure(EntityTypeBuilder<PeerAddressRuleEntity> entity)
    {
        entity
            .HasIndex(r => r.Address)
            .HasDatabaseName("ux_peer_address_rules_address")
            .IsUnique();

        entity
            .Property(r => r.Disposition)
            .HasConversion<string>();
    }
}

internal sealed class PeerKeyBlockEntityConfiguration : IEntityTypeConfiguration<PeerKeyBlockEntity>
{
    public void Configure(EntityTypeBuilder<PeerKeyBlockEntity> entity)
    {
        entity
            .HasIndex(b => b.KeyId)
            .HasDatabaseName("ux_peer_key_blocks_key_id")
            .IsUnique();
    }
}

internal sealed class PeerRequestNonceEntityConfiguration : IEntityTypeConfiguration<PeerRequestNonceEntity>
{
    public void Configure(EntityTypeBuilder<PeerRequestNonceEntity> entity)
    {
        entity
            .HasKey(n => new { n.PeerId, n.RequestId })
            .HasName("pk_peer_request_nonces");

        // The prune deletes by expiry.
        entity
            .HasIndex(n => n.ExpiresAt)
            .HasDatabaseName("ix_peer_request_nonces_expires_at");
    }
}
