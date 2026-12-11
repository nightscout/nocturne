using System.Text.Json;

namespace Nocturne.API.Helpers;

/// <summary>
/// A merge patch the server cannot read: its body is not a JSON object, or a field it names holds a
/// value its property's type cannot read. Thrown only by <see cref="JsonMergePatch.ApplyClientPatch{T}"/>,
/// so a <see cref="JsonException"/> from <see cref="JsonMergePatch.ApplyInPlace{T}"/> is not this.
/// </summary>
internal sealed class UnreadablePatchException : JsonException
{
    public UnreadablePatchException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
