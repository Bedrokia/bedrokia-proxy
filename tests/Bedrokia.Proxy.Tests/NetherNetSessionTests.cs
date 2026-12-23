using System.Net;
using System.Security.Cryptography;
using Bedrokia.Transport.NetherNet;

namespace Bedrokia.Proxy.Tests;

public class NetherNetSessionTests
{
    /// <summary>Every session changes a private SIPSorcery field: a version that renames it must fail here, not on a player.</summary>
    [Fact]
    public async Task ClientAndServerSessionsConnectWithTheShorterBurstPeriod()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var stop = new CancellationTokenSource();
        using var listener = new NetherNetListener(new IPEndPoint(IPAddress.Loopback, 0), key, _ => throw new InvalidOperationException(), true, null, sharedUdpPort: 0);
        _ = listener.RunAsync(stop.Token);
        var received = new TaskCompletionSource<byte[]>();
        listener.SessionOpened += session => session.PacketReceived += (_, data) => received.TrySetResult(data);

        var client = await NetherNetClient.ConnectAsync("127.0.0.1", listener.LocalEndPoint.Port, stop.Token);
        var message = RandomNumberGenerator.GetBytes(25_000);
        client.Send(message);
        Assert.Equal(message, await received.Task.WaitAsync(TimeSpan.FromSeconds(15)));

        client.Disconnect("done");
        stop.Cancel();
    }
}
