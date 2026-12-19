using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace IdmFake.Core.Tests;

public class HappyEyeballsTests
{
    [Fact]
    public void Interleave_alternates_families_starting_with_dns_order()
    {
        var v6a = IPAddress.Parse("2001:db8::1");
        var v6b = IPAddress.Parse("2001:db8::2");
        var v4a = IPAddress.Parse("192.0.2.1");
        var result = HappyEyeballs.Interleave(new[] { v6a, v6b, v4a });
        Assert.Equal(new[] { v6a, v4a, v6b }, result);
    }

    [Fact]
    public async Task Hanging_first_address_does_not_block_working_second_address()
    {
        // Mô phỏng IPv6 "treo": địa chỉ không định tuyến được, gói SYN không được trả lời.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var targets = new[] { new IPEndPoint(IPAddress.Parse("10.255.255.1"), port), new IPEndPoint(IPAddress.Loopback, port) };

        var sw = Stopwatch.StartNew();
        using var socket = await HappyEyeballs.RaceAsync(targets, TimeSpan.FromMilliseconds(250), CancellationToken.None);
        sw.Stop();
        listener.Stop();

        Assert.True(socket.Connected);
        Assert.Equal(IPAddress.Loopback, ((IPEndPoint)socket.RemoteEndPoint!).Address);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"mất {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Refused_address_moves_on_immediately_and_all_failing_throws()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int closedPort = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<SocketException>(() =>
            HappyEyeballs.RaceAsync(new[] { new IPEndPoint(IPAddress.Loopback, closedPort) }, TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }
}
