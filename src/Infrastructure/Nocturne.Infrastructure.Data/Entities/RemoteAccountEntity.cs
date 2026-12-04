using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Where a remote account (<see cref="SubjectKind.Remote"/>) comes from: its home server and its id
/// there. Platform-level, one row per remote account, and one account per person of a server.
/// </summary>
/// <remarks>
/// It says which account a peer's person is, never whether an account is remote: that is
/// <see cref="SubjectEntity.Kind"/>, which every read of a subject holds.
/// </remarks>
[Table("remote_accounts")]
public class RemoteAccountEntity : ISystemCreated
{
    [Key]
    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    public SubjectEntity? Subject { get; set; }

    /// <summary>The account's home server.</summary>
    [Column("peer_id")]
    public Guid PeerId { get; set; }

    public PeerEntity? Peer { get; set; }

    /// <summary>The account's id on its home server.</summary>
    [Column("remote_subject_id")]
    public Guid RemoteSubjectId { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }
}
