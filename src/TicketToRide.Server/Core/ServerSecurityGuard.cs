using System.Globalization;
using System.Text;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

/// <summary>
/// Lớp kiểm soát bảo mật & validate đầu vào độc lập cho Giai đoạn 9 (Task 9.2).
/// Không phụ thuộc WinForms hay GameLogic; không đổi chữ ký Protocol.cs / Payloads.cs.
/// </summary>
public static class ServerSecurityGuard
{
    // Giới hạn tầng kết nối & khung client gửi lên (khung dây tối đa vẫn do Framing.cs khóa ở 1 MiB)
    public const int MaxClientFrameBytes = 65_536;       // 64 KiB cho mọi thông điệp từ client
    public const int MaxConnections = 500;               // Tổng số kết nối TCP đồng thời
    public const int MaxFramesPerSecond = 40;            // Giới hạn tốc độ khung trượt / giây / kết nối
    public const int MaxRateLimitViolations = 3;         // Số lần vi phạm liên tiếp trước khi đóng socket

    // Giới hạn độ dài trường đầu vào (SEC-05)
    public const int MaxReqIdLength = 64;
    public const int MaxIdTokenLength = 8_192;           // 8 KB trần cho Firebase idToken
    public const int MaxCardIdsPerClaim = 20;            // Chặn danh sách CardIds rác phình RAM
    public const int MaxTicketCodesPerKeep = 10;         // Chặn danh sách TicketCodes rác phình RAM

    /// <summary>Kiểm tra reqId (tùy chọn). Chỉ chấp nhận ASCII chữ/số, '-', '_' và tối đa 64 ký tự.</summary>
    public static bool IsValidReqId(string? reqId)
    {
        if (string.IsNullOrEmpty(reqId)) return true;
        if (reqId.Length > MaxReqIdLength) return false;

        for (int i = 0; i < reqId.Length; i++)
        {
            char c = reqId[i];
            bool ok = (c is >= 'a' and <= 'z')
                      || (c is >= 'A' and <= 'Z')
                      || (c is >= '0' and <= '9')
                      || c == '-'
                      || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>Kiểm tra mã phòng đúng 6 chữ số ASCII ('0'..'9').</summary>
    public static bool IsValidRoomCode(string? roomCode)
    {
        if (string.IsNullOrEmpty(roomCode) || roomCode.Length != 6) return false;
        for (int i = 0; i < 6; i++)
        {
            if (roomCode[i] is < '0' or > '9') return false;
        }
        return true;
    }

    /// <summary>Kiểm tra Firebase idToken trước khi gọi HTTP ra ngoài (chặn chuỗi rỗng, quá lớn hoặc chứa ký tự điều khiển).</summary>
    public static bool IsValidIdToken(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return false;
        if (idToken.Length > MaxIdTokenLength) return false;
        return !HasControlOrFormatChars(idToken);
    }

    /// <summary>Kiểm tra & chuẩn hóa tên người chơi (1..Protocol.MaxPlayerNameLength ký tự, không ký tự điều khiển).</summary>
    public static bool TryValidateUsername(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (HasControlOrFormatChars(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > Protocol.MaxPlayerNameLength) return false;

        normalized = trimmed;
        return true;
    }

    /// <summary>Kiểm tra độ dài mảng CardIds trong ClaimRoutePayload.</summary>
    public static bool IsValidCardIdList(IReadOnlyCollection<Guid>? cardIds) =>
        cardIds is { Count: > 0 and <= MaxCardIdsPerClaim };

    /// <summary>Kiểm tra độ dài mảng TicketCodes trong KeepTicketsPayload.</summary>
    public static bool IsValidTicketCodeList(IReadOnlyCollection<string>? ticketCodes) =>
        ticketCodes is { Count: > 0 and <= MaxTicketCodesPerKeep };

    /// <summary>Phát hiện ký tự điều khiển (\r, \n, \0, Unicode Cc) và ký tự định dạng ẩn (Unicode Cf).</summary>
    public static bool HasControlOrFormatChars(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsControl(c)) return true;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) return true;
        }
        return false;
    }

    /// <summary>
    /// Lọc sạch ký tự điều khiển/xuống dòng/định dạng ẩn để chống Log Forging trên Console
    /// và vỡ hiển thị trên WinForms. Trả về chuỗi 1 dòng đã trim và cắt theo maxLength.
    /// </summary>
    public static string SanitizeSingleLine(string? raw, int maxLength)
    {
        if (string.IsNullOrEmpty(raw) || maxLength <= 0) return "";

        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        for (int i = 0; i < raw.Length && sb.Length < maxLength; i++)
        {
            char c = raw[i];
            if (c is '\r' or '\n' or '\t')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (char.IsControl(c)) continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            sb.Append(c);
        }

        return sb.ToString().Trim();
    }
}

/// <summary>
/// Bộ đếm giới hạn tốc độ khung theo cửa sổ trượt (dùng Environment.TickCount64 để miễn nhiễm nhảy đồng hồ hệ thống).
/// </summary>
public sealed class FrameRateLimiter
{
    readonly object _lock = new();
    readonly Queue<long> _timestamps = new();
    readonly int _maxCount;
    readonly long _windowMs;

    public FrameRateLimiter(int maxCount, TimeSpan window)
    {
        if (maxCount <= 0) throw new ArgumentOutOfRangeException(nameof(maxCount));
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        _maxCount = maxCount;
        _windowMs = (long)window.TotalMilliseconds;
    }

    public bool TryAcquire()
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            while (_timestamps.Count > 0 && now - _timestamps.Peek() >= _windowMs)
                _timestamps.Dequeue();

            if (_timestamps.Count >= _maxCount)
                return false;

            _timestamps.Enqueue(now);
            return true;
        }
    }
}