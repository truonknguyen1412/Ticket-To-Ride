using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

/// <summary>
/// Một thể hiện cho mỗi client: đọc khung, hàng đợi ghi (đúng một luồng ghi).
/// Không biết luật chơi. Hàng đợi ghi đầy (256 khung) thì đóng kết nối (mục 5.1).
/// Giai đoạn 9 (Task 9.2): thêm giới hạn tốc độ khung và trần kích thước khung client (64 KiB).
/// </summary>
public sealed class Connection
{
    readonly TcpClient _tcp;
    readonly NetworkStream _stream;
    readonly Channel<string> _outbox = Channel.CreateBounded<string>(
        new BoundedChannelOptions(Protocol.OutboxCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    readonly FrameRateLimiter _rateLimiter = new(
        ServerSecurityGuard.MaxFramesPerSecond,
        TimeSpan.FromSeconds(1));

    int _closed;
    int _rateViolations;
    long _lastSeenTicks = DateTime.UtcNow.Ticks;

    public Connection(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        RemoteEndPoint = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
    }

    public Guid Id { get; } = Guid.NewGuid();
    public string RemoteEndPoint { get; }
    public Session? Session { get; set; }
    public DateTime LastSeenUtc => new(Interlocked.Read(ref _lastSeenTicks), DateTimeKind.Utc);
    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    /// <summary>Số lần xác thực thất bại liên tiếp trên kết nối này (chống dò mật khẩu/token).</summary>
    public int AuthFailures { get; set; }

    /// <summary>Đẩy một khung vào hàng đợi ghi. Phòng chỉ gọi hàm này, không ghi thẳng vào socket.</summary>
    public bool Enqueue(string frame)
    {
        if (Volatile.Read(ref _closed) == 1) return false;
        if (_outbox.Writer.TryWrite(frame)) return true;
        Close();     // hàng đợi đầy: đóng và coi như ngắt kết nối
        return false;
    }

    public async Task RunAsync(Func<Connection, string, Task> onFrame, CancellationToken ct)
    {
        var writer = WriteLoopAsync(ct);
        await ReadLoopAsync(onFrame, ct);
        Close();
        await writer;
    }

    async Task ReadLoopAsync(Func<Connection, string, Task> onFrame, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !IsClosed)
            {
                var json = await Framing.ReadAsync(_stream, ct);
                if (json == null) break;

                // SEC-02: Chặn flood khung vượt ngưỡng khung/giây (không gia hạn LastSeenUtc)
                if (!_rateLimiter.TryAcquire())
                {
                    _rateViolations++;
                    Enqueue(Message.Create(
                        MessageTypes.Error,
                        new ErrorPayload(ErrorCodes.TooManyAttempts, "Bạn gửi yêu cầu quá nhanh. Vui lòng chậm lại.")).ToJson());

                    if (_rateViolations >= ServerSecurityGuard.MaxRateLimitViolations)
                    {
                        Close();
                        break;
                    }
                    continue;
                }

                // SEC-05: Khung client > 64 KiB (tầng dây Framing.cs vẫn khóa cứng 1 MiB)
                if (Encoding.UTF8.GetByteCount(json) > ServerSecurityGuard.MaxClientFrameBytes)
                {
                    _rateViolations++;
                    Enqueue(Message.Create(
                        MessageTypes.Error,
                        new ErrorPayload(ErrorCodes.BadMessage, "Kích thước thông điệp vượt quá giới hạn cho phép.")).ToJson());

                    if (_rateViolations >= ServerSecurityGuard.MaxRateLimitViolations)
                    {
                        Close();
                        break;
                    }
                    continue;
                }

                _rateViolations = 0;
                Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);
                await onFrame(this, json);      // chờ xong mới đọc khung kế tiếp -> giữ đúng thứ tự
            }
        }
        catch (Exception)
        {
            // socket lỗi/đóng, khung sai kích thước...: coi như ngắt kết nối
        }
    }

    async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _outbox.Reader.ReadAllAsync(ct))
                await Framing.WriteAsync(_stream, frame, ct);
        }
        catch (Exception)
        {
            Close();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        _outbox.Writer.TryComplete();
        try { _tcp.Close(); } catch { }
    }
}