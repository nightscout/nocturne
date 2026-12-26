using Nocturne.Core.Contracts.V4;

namespace Nocturne.Connectors.NocturneRemote;

/// <summary>The local copies of the remote's patient devices and insulins, which an imported record refers to.</summary>
/// <remarks>
///     A device is referred to only while its copy is live, since the reference is a foreign key. An insulin's is
///     not, and is given even before the copy is stored or after a person deleted it: a dose that names an insulin
///     and refers to none has one created for it.
/// </remarks>
public sealed record PatientLinks(MirroredRows Devices, MirroredRows Insulins)
{
    /// <summary>A tenant that copies neither.</summary>
    public static PatientLinks None { get; } = new(MirroredRows.None, MirroredRows.None);
}
