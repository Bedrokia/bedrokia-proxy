using Bedrokia.Protocol;
using Bedrokia.Proxy;

namespace Bedrokia.Proxy.Tests;

public class ProxyTests
{
    [Fact]
    public void SwapsThePlayerIdBothWays()
    {
        // MovePlayer of the player on the new server (id 300) reaches the client with its first id (5), and back.
        var fromServer = Packets.MovePlayer(300, 1, 2, 3, 0, 0, 0, teleport: true, onGround: false);
        var toClient = EntityIds.Swap(fromServer, 300, 5);
        Assert.Equal(Packets.MovePlayer(5, 1, 2, 3, 0, 0, 0, teleport: true, onGround: false), toClient);
        Assert.Equal(fromServer, EntityIds.Swap(toClient, 5, 300));

        // An entity of the new server that has the client's id gets the server's player id instead: no collision.
        Assert.Equal(Packets.RemoveActor(300), EntityIds.Swap(Packets.RemoveActor(5), 300, 5));
    }

    [Fact]
    public void Swaps_the_player_id_of_windows_links_and_player_lists()
    {
        static byte[] Open(long id) => new BedrockWriter().VarUInt32(46).Byte(3).Byte(0).BlockPos(-4, 70, 900).VarInt64(id).ToArray();
        static byte[] Link(long id) => new BedrockWriter().VarUInt32(41).VarInt64(id).VarInt64(77).Byte(1).Bool(true).Bool(true).Float32(0).ToArray();
        Assert.Equal(Open(5), EntityIds.Swap(Open(300), 300, 5));
        Assert.Equal(Open(-1), EntityIds.Swap(Open(-1), 300, 5));
        Assert.Equal(Link(5), EntityIds.Swap(Link(300), 300, 5));

        var skin = PlayerPackets.CustomSkin("skin", 64, 64, new byte[64 * 64 * 4]);
        Guid one = Guid.NewGuid(), two = Guid.NewGuid(), three = Guid.NewGuid();
        byte[] List(long x, long y, long z) => PlayerPackets.PlayerListAdd([new(one, x, "One", "1", 7, skin), new(two, y, "Two", "2", 1, skin), new(three, z, "Three", "3", 1, skin)]);
        Assert.Equal(List(5, 42, 300), EntityIds.Swap(List(300, 42, 5), 300, 5));
        var other = List(1, 2, 3);
        Assert.Same(other, EntityIds.Swap(other, 300, 5));

        byte[] Add(long id) => PlayerPackets.AddPlayer(new(one, id, "One", "1", 7, skin), 1, 2, 3, 0, 0, 0);
        Assert.Equal(Add(300), EntityIds.Swap(Add(5), 300, 5));
    }

    [Fact]
    public void A_window_closed_during_a_switch_is_answered()
    {
        var close = new BedrockWriter().VarUInt32(47).Byte(3).Byte(0).Bool(true).ToArray();
        Assert.Equal(new BedrockWriter().VarUInt32(47).Byte(3).Byte(0).Bool(false).ToArray(), PlayerSession.ContainerCloseAnswer(close));
        Assert.Null(PlayerSession.ContainerCloseAnswer(new BedrockWriter().VarUInt32(47).Byte(0xFF).Byte(0).Bool(false).ToArray()));
        Assert.Null(PlayerSession.ContainerCloseAnswer(Packets.RemoveActor(3)));
    }

    [Fact]
    public void Recipes_the_client_already_has_are_not_sent_again()
    {
        static byte[] Recipes(byte content) => new BedrockWriter().VarUInt32(52).Byte(content).ToArray();
        var had = new Dictionary<uint, string>();
        Assert.False(PlayerSession.IsRepeated(had, Recipes(1)));
        Assert.True(PlayerSession.IsRepeated(had, Recipes(1)));
        Assert.False(PlayerSession.IsRepeated(had, Recipes(2))); // another server, other recipes
        Assert.False(PlayerSession.IsRepeated(had, Recipes(1))); // and back: the client only has the last ones
        Assert.False(PlayerSession.IsRepeated(had, Packets.RemoveActor(3)));
        Assert.False(PlayerSession.IsRepeated(had, Packets.RemoveActor(3)));
    }

    [Fact]
    public void LeavesOtherPacketsAndIdsAlone()
    {
        var other = Packets.RemoveActor(42);
        Assert.Same(other, EntityIds.Swap(other, 300, 5));
        var text = Packets.Text(TextType.Raw, "hi");
        Assert.Same(text, EntityIds.Swap(text, 300, 5));
        // Respawn: Vec3 and a state byte before the id.
        var respawn = new BedrockWriter().VarUInt32(45).Vec3(1, 2, 3).Byte(1).VarUInt64(300).ToArray();
        Assert.Equal(new BedrockWriter().VarUInt32(45).Vec3(1, 2, 3).Byte(1).VarUInt64(5).ToArray(), EntityIds.Swap(respawn, 300, 5));
    }

    [Fact]
    public void Writes_the_1_26_70_layouts()
    {
        Assert.Equal(new BedrockWriter().VarUInt32(143).UInt16(256).UInt16(0).Bool(false).Byte(0).Float32(0).Byte(0).ToArray(),
            Packets.NetworkSettings(256));
        Assert.Equal(new BedrockWriter().VarUInt32(85).String("a").UInt16(19132).Bool(false).Bool(false).Bool(false).ToArray(),
            Packets.Transfer("a", 19132));
        Assert.Equal(new BedrockWriter().VarUInt32(9).Bool(false).Byte(2).Byte(3).String("hi").VarUInt32(0).Bool(false)
            .String("").String("").Bool(false).ToArray(), Packets.Text(TextType.Popup, "hi"));
    }

    [Fact]
    public void Walks_every_player_list_entry()
    {
        var skin = PlayerPackets.CustomSkin("skin", 64, 64, new byte[64 * 64 * 4]);
        var reader = new BedrockReader(PlayerPackets.PlayerListAdd(
            [new(Guid.NewGuid(), 1, "One", "123", 7, skin), new(Guid.NewGuid(), 2, "Two", "456", 1, skin)]));
        reader.VarUInt32();
        Assert.Equal(2u, reader.VarUInt32());
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(1u, reader.VarUInt32()); // add
            reader.Bytes(17); // legacy action, UUID
            PlayerSession.SkipPlayerListEntry(ref reader);
        }
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void FindsTransferTargets()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "proxy.properties");
            // The old "servers" key is moved to servers.properties.
            File.WriteAllText(path, "servers=lobby=127.0.0.1:19133, survie=127.0.0.1:19134\ndefault-server=lobby\n");
            var config = ProxyConfig.Load(path);
            Assert.Equal("survie", config.FindTransferTarget("SURVIE", 0)?.Name);
            Assert.Equal("survie", config.FindTransferTarget("surv", 0)?.Name); // a name only one server starts with
            Assert.Equal("survie", config.FindTransferTarget("play.example.com", 19134)?.Name); // public address, same port
            Assert.Null(config.FindTransferTarget("other.example.com", 19132));
            Assert.Equal("lobby", config.DefaultServer.Name);
            Assert.Contains("webrtc-ports=auto", File.ReadAllText(path)); // missing keys are written with their default

            // Edited while the proxy runs: used at once; a broken file keeps the previous list.
            var servers = Path.Combine(dir, "servers.properties");
            File.WriteAllText(servers, "default=faction\nlobby=10.0.0.1:19135\nfaction=10.0.0.1:19136\n");
            File.SetLastWriteTimeUtc(servers, DateTime.UtcNow.AddSeconds(5));
            Assert.Equal("faction", config.DefaultServer.Name);
            Assert.Equal(19136, config.Find("faction")?.Port);
            File.WriteAllText(servers, "lobby=no-port\n");
            File.SetLastWriteTimeUtc(servers, DateTime.UtcNow.AddSeconds(10));
            Assert.Equal(2, config.Servers.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_proxy_serves_its_resource_packs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "proxy-packs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "pack"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "pack", "manifest.json"),
                """{"format_version":2,"header":{"name":"Test","uuid":"0db3592a-cdd6-c43f-6133-dde3fad30f1e","version":[1,2,1]},"modules":[{"type":"resources","uuid":"af715979-f448-b3a4-7157-dc2251878c62","version":[1,2,1]}]}""");
            var packs = Bedrokia.Proxy.ResourcePacks.Load(dir);
            var pack = Assert.Single(packs.All);
            Assert.Equal("1.2.1", pack.Version);
            Assert.Same(pack, packs.ById(pack.Id));
            Assert.NotNull(Bedrokia.Proxy.ResourcePacks.ChunkPacket(pack, 0));
            Assert.Null(Bedrokia.Proxy.ResourcePacks.ChunkPacket(pack, 1)); // a single chunk
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
