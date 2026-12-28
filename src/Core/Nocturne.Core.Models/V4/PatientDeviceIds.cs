using System.Buffers.Binary;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Mints <see cref="PatientDevice"/> ids: version 7 uuids, each sorting after every id this process minted
/// before it, by <see cref="Guid.CompareTo(Guid)"/> and by PostgreSQL's uuid order alike. Devices saved
/// together tie in <see cref="PatientDevicePriority"/> down to their ids, so they keep the order they were
/// created in rather than the order of a millisecond's random bits.
/// </summary>
public static class PatientDeviceIds
{
    /// <summary>
    /// Written as <see cref="IPatientDeviceLinked.PatientDeviceId"/>, states that a record came from no
    /// registered device.
    /// </summary>
    public static readonly Guid None = Guid.Empty;

    private const ulong RandBMask = 0x3FFF_FFFF_FFFF_FFFF;

    private static readonly Lock Gate = new();
    private static Guid _last;

    /// <summary>A new device id, after every one minted before it.</summary>
    public static Guid Next() => Next(Guid.CreateVersion7());

    /// <summary><paramref name="candidate"/>, or, when it would not sort last, the id after the last.</summary>
    internal static Guid Next(Guid candidate)
    {
        lock (Gate)
        {
            if (candidate.CompareTo(_last) <= 0)
                candidate = After(_last);
            _last = candidate;
            return candidate;
        }
    }

    /// <summary>
    /// The version 7 uuid after <paramref name="id"/>: its random tail plus one, or, when the tail is spent,
    /// a fresh id a millisecond later.
    /// </summary>
    internal static Guid After(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        var tail = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
        var randB = tail & RandBMask;
        if (randB == RandBMask)
        {
            var millis = 0L;
            foreach (var b in bytes[..6])
                millis = (millis << 8) | b;
            return Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(millis + 1));
        }

        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], (tail & ~RandBMask) | (randB + 1));
        return new Guid(bytes, bigEndian: true);
    }
}
