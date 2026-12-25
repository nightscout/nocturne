using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nocturne.Connectors.MyLife.Services;

/// <summary>Reads what mylife sends: JSON lists in the files of an encrypted ZIP.</summary>
public static class MyLifeArchiveReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <exception cref="InvalidDataException">The data cannot be decrypted, unpacked or parsed.</exception>
    public static IReadOnlyList<T> Read<T>(string encrypted)
    {
        try
        {
            using var memory = new MemoryStream(MyLifeDecryptor.Decrypt(encrypted));
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
            var results = new List<T>();

            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                results.AddRange(JsonSerializer.Deserialize<List<T>>(reader.ReadToEnd(), JsonOptions) ?? []);
            }

            return results;
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("it does not decrypt", ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("its JSON does not parse", ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            throw new InvalidDataException("it is not an undamaged ZIP file", ex);
        }
    }
}
