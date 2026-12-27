using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Bedrokia.Proxy;

/// <summary>
/// The resource pack of one player (player_packs/&lt;xuid&gt;.zip), sent in parts by the server the player is on and
/// offered with the common packs at the next login. Not thread-safe: its session's lock protects it.
/// </summary>
internal sealed class PlayerPack(string directory, string xuid)
{
    public const string PartMessage = "bedrokia:player_pack", ReloadMessage = "bedrokia:reload";
    private const int MaxSize = 2 * 1024 * 1024, MaxParts = 64, MaxPartLength = 60_000, MaxEntries = 1000, MaxUnpackedSize = 32 * 1024 * 1024;

    // Null without a plain xuid: it is a file name.
    private readonly string? _path = xuid.Length is > 0 and <= 20 && xuid.All(char.IsAsciiDigit) ? Path.Combine(directory, xuid + ".zip") : null;
    private MemoryStream? _received;
    private int _next, _count;
    private string _sha = "";

    /// <summary>The stored pack; null without one, or when it is damaged (logged).</summary>
    public ResourcePack? Load()
    {
        if (_path is null || !File.Exists(_path))
            return null;
        try
        {
            return Validate(File.ReadAllBytes(_path));
        }
        catch (Exception e) // whatever is wrong with the file, the player joins without it
        {
            ProxyServer.Log($"Player pack {Path.GetFileName(_path)} could not be read: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// One "index/count/sha256/base64" message (index from 0, in order; count 0 removes the pack). The pack is stored
    /// with the last part. Returns what to log, or null while parts are missing.
    /// </summary>
    public string? Receive(string value)
    {
        try
        {
            return ReceivePart(value);
        }
        catch (Exception e) // a bad pack must not cost the player the connection
        {
            _received = null;
            return $"player pack refused: {e.Message}";
        }
    }

    private string? ReceivePart(string value)
    {
        if (_path is null)
            throw new InvalidDataException("no valid xuid.");
        var fields = value.Split('/', 4); // base64 has slashes too
        if (fields.Length < 2 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count > MaxParts)
            throw new InvalidDataException("malformed part.");
        if (count == 0)
        {
            _received = null;
            if (File.Exists(_path))
                File.Delete(_path);
            return "player pack removed.";
        }
        if (fields.Length < 4 || fields[3].Length > MaxPartLength)
            throw new InvalidDataException("malformed part.");
        if (index == 0)
            (_received, _next, _count, _sha) = (new MemoryStream(), 0, count, fields[2]);
        if (_received is null || index != _next || count != _count || fields[2] != _sha)
            throw new InvalidDataException($"unexpected part {index}/{count}.");
        _received.Write(Convert.FromBase64String(fields[3]));
        if (_received.Length > MaxSize)
            throw new InvalidDataException("too big.");
        if (++_next < _count)
            return null;

        var data = _received.ToArray();
        _received = null;
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(_sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("wrong sha256.");
        Validate(data);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(_path + ".tmp", data);
        File.Move(_path + ".tmp", _path, overwrite: true); // a stop in the middle never leaves half a pack
        return $"player pack stored ({data.Length / 1024} KiB).";
    }

    private static ResourcePack Validate(byte[] data)
    {
        if (data.Length > MaxSize)
            throw new InvalidDataException("too big.");
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxEntries)
            throw new InvalidDataException("too many files.");
        var buffer = new byte[81920];
        long unpacked = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.StartsWith('/') || entry.FullName.IndexOfAny(['\\', ':', '\0']) >= 0 || entry.FullName.Split('/').Contains(".."))
                throw new InvalidDataException("unsafe file name.");
            // Really unpacked: the sizes written in a zip can lie.
            using var stream = entry.Open();
            for (int read; (read = stream.Read(buffer)) > 0;)
                if ((unpacked += read) > MaxUnpackedSize)
                    throw new InvalidDataException("too big once unpacked.");
        }
        return ResourcePacks.Read(data, "player pack") ?? throw new InvalidDataException("no manifest.json with a \"resources\" module.");
    }
}
