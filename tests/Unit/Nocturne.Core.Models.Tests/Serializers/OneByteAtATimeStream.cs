namespace Nocturne.Core.Models.Tests.Serializers;

/// <summary>Hands the serializer one byte per read, so it reads a value in partial buffers as a request body is read.</summary>
internal sealed class OneByteAtATimeStream(byte[] bytes) : MemoryStream(bytes)
{
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
}
