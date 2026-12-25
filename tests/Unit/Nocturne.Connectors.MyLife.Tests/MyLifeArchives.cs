using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Nocturne.Connectors.MyLife.Configurations.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;

namespace Nocturne.Connectors.MyLife.Tests;

/// <summary>The archives mylife serves: JSON files in a ZIP, encrypted on the wire.</summary>
internal static class MyLifeArchives
{
    public static byte[] Zip(params string[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < files.Length; i++)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"{i}.json").Open());
                writer.Write(files[i]);
            }
        }

        return memory.ToArray();
    }

    public static string Encrypted(params string[] files) => EncryptedBytes(Zip(files));

    public static string EncryptedBytes(byte[] content)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(MyLifeConstants.Crypto.ZipAesKey);
        return Convert.ToBase64String(aes.EncryptCbc(
            content, Encoding.UTF8.GetBytes(MyLifeConstants.Crypto.ZipAesIv)));
    }

    public static IReadOnlyList<MyLifeEvent> Events(string json) => MyLifeArchiveReader.ReadEvents(Zip(json));

    public static IReadOnlyList<MyLifePumpSettingsReadout> Readouts(string json) =>
        MyLifeArchiveReader.ReadPumpSettings(Zip(json));

    /// <summary>The number mylife writes for a time: 100 ns ticks since 1970.</summary>
    public static long Ticks(DateTime at) => (at - DateTime.UnixEpoch).Ticks;
}
