using System.Net;
using System.Net.Sockets;

namespace IdmFake.Core;

/// <summary>
/// Kết nối TCP kiểu "Happy Eyeballs" (RFC 8305): thử các địa chỉ IPv6/IPv4 xen kẽ, lệch nhau
/// một chút, địa chỉ nào xong trước thì dùng.
/// Lý do: .NET mặc định thử lần lượt từng địa chỉ. Đã đo trên mạng thật: IPv6 tới proof.ovh.net
/// treo hơn 15 giây (không báo lỗi), IPv4 kết nối trong 270 ms; HttpClient mất 22,4 giây mới
/// chuyển sang IPv4, vượt ConnectTimeout 20 giây nên lượt tải đứng mãi ở "Đang kết nối".
/// </summary>
public static class HappyEyeballs
{
    public static readonly TimeSpan AttemptDelay = TimeSpan.FromMilliseconds(250);

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        var targets = Interleave(addresses).Select(a => new IPEndPoint(a, endpoint.Port)).ToList();
        var socket = await RaceAsync(targets, AttemptDelay, ct).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>Xếp xen kẽ theo họ địa chỉ, giữ thứ tự DNS và họ đứng đầu: v6, v4, v6, v4...</summary>
    public static List<IPAddress> Interleave(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count == 0) return new List<IPAddress>();
        var firstFamily = addresses[0].AddressFamily;
        var primary = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily == firstFamily));
        var secondary = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily != firstFamily));
        var result = new List<IPAddress>(addresses.Count);
        while (primary.Count > 0 || secondary.Count > 0)
        {
            if (primary.Count > 0) result.Add(primary.Dequeue());
            if (secondary.Count > 0) result.Add(secondary.Dequeue());
        }
        return result;
    }

    /// <summary>
    /// Bắt đầu lần thử kế tiếp sau mỗi khoảng delay, hoặc ngay khi một lần thử thất bại.
    /// Trả về socket đầu tiên kết nối được; hủy và đóng các lần thử còn lại.
    /// </summary>
    public static async Task<Socket> RaceAsync(IReadOnlyList<IPEndPoint> targets, TimeSpan delay, CancellationToken ct)
    {
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = new List<(Task Task, Socket Socket)>();
        Exception? lastError = null;
        int next = 0;

        try
        {
            while (true)
            {
                if (next < targets.Count)
                {
                    var target = targets[next++];
                    var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    attempts.Add((socket.ConnectAsync(target, raceCts.Token).AsTask(), socket));
                }
                if (attempts.Count == 0)
                    throw lastError ?? new SocketException((int)SocketError.HostUnreachable);

                var pending = attempts.Select(a => a.Task).ToList();
                Task? timer = next < targets.Count ? Task.Delay(delay, raceCts.Token) : null;
                if (timer != null) pending.Add(timer);

                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (finished == timer) continue;

                int index = attempts.FindIndex(a => a.Task == finished);
                var (task, sock) = attempts[index];
                attempts.RemoveAt(index);
                if (task.IsCompletedSuccessfully)
                    return sock;

                lastError = task.Exception?.InnerException ?? lastError;
                sock.Dispose();
                // Lần thử hỏng: vòng lặp sau mở ngay lần kế tiếp, không chờ hết delay.
            }
        }
        finally
        {
            raceCts.Cancel();
            foreach (var (_, sock) in attempts) sock.Dispose();
        }
    }
}
