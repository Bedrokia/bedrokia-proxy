using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Bedrokia.Protocol;
using Bedrokia.Proxy;

namespace Bedrokia.Proxy.Tests;

public sealed class PlayerPackTests : IDisposable
{
    private const string Manifest =
        """{"format_version":2,"header":{"name":"Own","uuid":"1db3592a-cdd6-c43f-6133-dde3fad30f1e","version":[1,0,0]},"modules":[{"type":"resources","uuid":"bf715979-f448-b3a4-7157-dc2251878c62","version":[1,0,0]}]}""";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "player-packs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(data);
            }
        return buffer.ToArray();
    }

    private static byte[] GoodZip() => Zip(("manifest.json", Encoding.UTF8.GetBytes(Manifest)), ("ui/a.bin", RandomNumberGenerator.GetBytes(100_000)));

    private static string[] Parts(byte[] zip)
    {
        var sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        var parts = zip.Chunk(45_000).ToArray();
        return [.. parts.Select((p, i) => $"{i}/{parts.Length}/{sha}/{Convert.ToBase64String(p)}")];
    }

    private static string? Send(PlayerPack pack, params string[] parts) => parts.Select(pack.Receive).ToList()[^1];

    [Fact]
    public void Stores_replaces_and_removes_the_pack()
    {
        var pack = new PlayerPack(_dir, "2535400000000001");
        Assert.Null(pack.Load());
        foreach (var zip in new[] { GoodZip(), GoodZip() })
        {
            var parts = Parts(zip);
            Assert.Equal(3, parts.Length);
            Assert.Null(Send(pack, parts[..2]));
            Assert.Contains("stored", Send(pack, parts[2]));
            Assert.Equal(zip, pack.Load()!.Data);
        }
        Assert.Equal("2535400000000001.zip", Path.GetFileName(Assert.Single(Directory.GetFiles(_dir))));
        Assert.Contains("removed", Send(pack, "0/0//"));
        Assert.Null(pack.Load());
    }

    [Fact]
    public void Refuses_bad_parts_and_keeps_the_stored_pack()
    {
        var pack = new PlayerPack(_dir, "1");
        var stored = GoodZip();
        Send(pack, Parts(stored));
        var p = Parts(GoodZip());
        string[][] bad =
        [
            [""], ["x"], ["-1/3/a/"], ["0/65/a/"], ["0/1/a"], ["0/1/a/!!"], ["0/1/a/" + new string('A', 60_004)],
            [p[1]], [p[0], p[2]], [p[0], Parts(stored)[1]],
            ["0/1/" + new string('0', 64) + "/" + Convert.ToBase64String(Zip(("manifest.json", Encoding.UTF8.GetBytes(Manifest))))],
            Parts(RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 1)),
        ];
        foreach (var parts in bad)
            Assert.Contains("refused", Send(pack, parts));
        Assert.Contains("refused", Send(pack, p[2])); // nothing left of an upload after an error
        Assert.Equal(stored, pack.Load()!.Data);
    }

    [Fact]
    public void Refuses_bad_zips()
    {
        var pack = new PlayerPack(_dir, "1");
        var manifest = ("manifest.json", Encoding.UTF8.GetBytes(Manifest));
        byte[][] bad =
        [
            [1, 2, 3], Zip(("a.txt", [1])), Zip(("manifest.json", "{}"u8.ToArray())), Zip(("manifest.json", "[]"u8.ToArray())),
            Zip(("manifest.json", Encoding.UTF8.GetBytes(Manifest.Replace("resources", "data")))),
            Zip(manifest, ("../a", [1])), Zip(manifest, ("a/../../b", [1])), Zip(manifest, ("/a", [1])), Zip(manifest, ("..\\a", [1])), Zip(manifest, ("C:/a", [1])),
            Zip([manifest, .. Enumerable.Range(0, 1000).Select(i => ($"f{i}", Array.Empty<byte>()))]),
            Zip(manifest, ("bomb", new byte[33 * 1024 * 1024])),
        ];
        foreach (var zip in bad)
            Assert.Contains("refused", Send(pack, Parts(zip)));
        Assert.False(Directory.Exists(_dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../1")]
    [InlineData("12a")]
    [InlineData("١٢")]
    public void Only_digits_make_a_file(string xuid) =>
        Assert.Contains("refused", Send(new PlayerPack(_dir, xuid), Parts(GoodZip())));

    [Fact]
    public void The_own_pack_is_first_and_a_damaged_one_is_left_out()
    {
        var pack = new PlayerPack(_dir, "1");
        Send(pack, Parts(GoodZip()));
        var commonDir = Path.Combine(_dir, "common");
        Directory.CreateDirectory(commonDir);
        File.WriteAllBytes(Path.Combine(commonDir, "c.zip"), Zip(("manifest.json", Encoding.UTF8.GetBytes(Manifest.Replace("1db3592a", "0db3592a")))));
        var common = ResourcePacks.Load(commonDir);
        var own = pack.Load()!;

        var packs = common.With(own);
        Assert.Equal([own, common.All[0]], packs.All);
        Assert.Same(own, packs.ById(own.Id));
        var r = new BedrockReader(packs.StackPacket(false));
        r.VarUInt32();
        r.Bool();
        Assert.Equal(2u, r.VarUInt32());
        Assert.Equal(own.Uuid.ToString(), r.String());
        Assert.Same(common, common.With(common.All[0])); // same UUID as a common pack

        File.WriteAllBytes(Path.Combine(_dir, "1.zip"), own.Data[..50_000]);
        Assert.Null(pack.Load());
        Assert.Same(common, common.With(null));
    }

    [Fact]
    public void Reloads_once_per_ten_seconds()
    {
        var proxy = new ProxyServer(new ProxyConfig());
        var now = DateTime.UtcNow;
        Assert.True(proxy.TryReload("1", now));
        Assert.False(proxy.TryReload("1", now.AddSeconds(9)));
        Assert.True(proxy.TryReload("2", now));
        Assert.True(proxy.TryReload("1", now.AddSeconds(10)));
    }
}
