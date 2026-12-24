using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TicketToRide.Shared.Net;

namespace TicketToRide.TestClient;

/// <summary>
/// Kịch bản kiểm thử bảo mật & độ tin cậy tự động — Giai đoạn 9 (Task 9.2).
/// Chạy trên server chế độ --dev: dotnet run --project src/TicketToRide.TestClient -- sec9 [host] [port]
/// </summary>
public static class SecurityStage9Scenario
{
    const string DefaultMapVersion = "2.0";

    public static async Task<int> RunAsync(string[] args)
    {
        string host = args.Length >= 2 && !args[1].StartsWith('-') ? args[1] : "127.0.0.1";
        int port = args.Length >= 3 && int.TryParse(args[2], out var p) ? p : 5000;

        Console.WriteLine($"=== KIỂM THỬ BẢO MẬT & ĐỘ TIN CẬY — GIAI ĐOẠN 9 (sec9) -> {host}:{port} ===");
        int passed = 0;
        int failed = 0;
        int skipped = 0;

        async Task RunCase(string code, string name, Func<Task<bool?>> test)
        {
            try
            {
                bool? ok = await test();
                if (ok == null)
                {
                    skipped++;
                    Console.WriteLine($"[SKIP] {code} | {name}");
                }
                else if (ok == true)
                {
                    passed++;
                    Console.WriteLine($"[PASS] {code} | {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"[FAIL] {code} | {name}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"[FAIL] {code} | {name} — Ngoại lệ: {ex.Message}");
            }
        }

        // SEC9-01: Khung vượt 1 MiB (1_048_577 byte) phải bị ngắt socket
        await RunCase("SEC9-01", "Khung > 1 MiB bị ngắt socket", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            var hdr = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(hdr, Protocol.MaxFrameBytes + 1);
            await s.WriteAsync(hdr);
            await s.FlushAsync();
            return await ExpectClosedAsync(s, 2000);
        });

        // SEC9-02: Khung dài 0 hoặc âm phải bị ngắt socket
        await RunCase("SEC9-02", "Khung có độ dài 0 / âm bị ngắt socket", async () =>
        {
            foreach (int badLen in new[] { 0, -5 })
            {
                using var tcp = await ConnectAsync(host, port);
                var s = tcp.GetStream();
                var hdr = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(hdr, badLen);
                await s.WriteAsync(hdr);
                await s.FlushAsync();
                if (!await ExpectClosedAsync(s, 2000)) return false;
            }
            return true;
        });

        // SEC9-03: Khung client > 64 KiB (70 KiB JSON) bị từ chối bằng ERROR BAD_MESSAGE
        await RunCase("SEC9-03", "Khung client > 64 KiB bị từ chối BAD_MESSAGE", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            var padding = new string('A', 70_000);
            var msg = Message.Create(MessageTypes.Ping, new { pad = padding }, "sec03");
            await Framing.WriteAsync(s, msg.ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && IsError(resp, ErrorCodes.BadMessage);
        });

        // SEC9-04: JSON lỗi cú pháp bị từ chối BAD_MESSAGE
        await RunCase("SEC9-04", "JSON hỏng cú pháp bị từ chối BAD_MESSAGE", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            await Framing.WriteAsync(s, "{not-valid-json");
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && IsError(resp, ErrorCodes.BadMessage);
        });

        // SEC9-05: Sai version giao thức bị từ chối UNSUPPORTED_VERSION
        await RunCase("SEC9-05", "Sai Protocol.Version bị từ chối UNSUPPORTED_VERSION", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            var msg = new Message { Type = MessageTypes.Hello, Version = 99, ReqId = "sec05" };
            await Framing.WriteAsync(s, msg.ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && IsError(resp, ErrorCodes.UnsupportedVersion);
        });

        // SEC9-06: Gửi CREATE_ROOM trước HELLO bị từ chối AUTH_REQUIRED hoặc HELLO_REQUIRED
        await RunCase("SEC9-06", "Gửi lệnh phòng trước HELLO bị từ chối AUTH_REQUIRED/HELLO_REQUIRED", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            await Framing.WriteAsync(s, Message.Create(MessageTypes.CreateRoom, null, "sec06").ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && (IsError(resp, ErrorCodes.AuthRequired) || IsError(resp, ErrorCodes.HelloRequired));
        });

        // SEC9-07: Loại thông điệp giả mạo bị từ chối UNKNOWN_TYPE
        await RunCase("SEC9-07", "Thông điệp lạ (HACK_ADD_SCORE) bị từ chối UNKNOWN_TYPE", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            if (!await HelloDevAsync(s, "SecUser07")) return false;
            await Framing.WriteAsync(s, Message.Create("HACK_ADD_SCORE", new { score = 9999 }, "sec07").ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && IsError(resp, ErrorCodes.UnknownType);
        });

        // SEC9-08: Chèn trường score/rankPoints/isHost giả trong payload vẫn bị bỏ qua
        await RunCase("SEC9-08", "Giả mạo score/rankPoints/isHost trong payload bị bỏ qua", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            if (!await HelloDevAsync(s, "SecUser08")) return false;
            var raw = """{"type":"JOIN_ROOM","reqId":"sec08","version":1,"payload":{"roomCode":"000000","score":9999,"rankPoints":99999,"isHost":true}}""";
            await Framing.WriteAsync(s, raw);
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && IsError(resp, ErrorCodes.RoomNotFound);
        });

        // SEC9-09: reqId quá dài (>64 ký tự) hoặc chứa ký tự không hợp lệ
        await RunCase("SEC9-09", "ReqId quá dài / chứa ký tự cấm bị từ chối", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            var badReq = new string('x', 80) + "\r\n";
            await Framing.WriteAsync(s, Message.Create(MessageTypes.Ping, null, badReq).ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            return resp != null && (IsError(resp, ErrorCodes.BadMessage) || IsError(resp, ErrorCodes.BadPayload));
        });

        // SEC9-10: Mã phòng sai định dạng (không đúng 6 chữ số)
        await RunCase("SEC9-10", "RoomCode sai định dạng bị từ chối BAD_PAYLOAD", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            if (!await HelloDevAsync(s, "SecUser10")) return false;
            foreach (var badCode in new[] { "12", "abcdef", "1234567", "12 345" })
            {
                await Framing.WriteAsync(s, Message.Create(MessageTypes.JoinRoom, new JoinRoomPayload(badCode), "sec10").ToJson());
                var resp = await ReadMessageAsync(s, 3000);
                if (resp == null || !IsError(resp, ErrorCodes.BadPayload)) return false;
            }
            return true;
        });

        // SEC9-11: Ký tự điều khiển \r\n\0 trong tên người chơi (chống Log Forging)
        await RunCase("SEC9-11", "Ký tự điều khiển \\r\\n\\0 trong playerName bị chặn hoặc lọc sạch", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            await Framing.WriteAsync(s, Message.Create(MessageTypes.Hello, new HelloPayload("Bot\r\n[OK ] FAKE\0", null, DefaultMapVersion), "sec11").ToJson());
            var resp = await ReadMessageAsync(s, 3000);
            if (resp == null) return false;
            if (resp.Type == MessageTypes.Error) return true;
            if (resp.Type == MessageTypes.Welcome)
            {
                var wp = resp.ReadPayload<WelcomePayload>();
                var name = wp?.PlayerName ?? "";
                return !name.Contains('\r') && !name.Contains('\n') && !name.Contains('\0');
            }
            return false;
        });

        // SEC9-12: idToken > 8 KB, CHECK_USERNAME > 20 ký tự và FRIEND_ADD > 20 ký tự bị chặn sớm
        await RunCase("SEC9-12", "idToken > 8 KB, CHECK_USERNAME & FRIEND_ADD > 20 ký tự bị chặn", async () =>
        {
            using var tcp1 = await ConnectAsync(host, port);
            var s1 = tcp1.GetStream();
            var hugeToken = new string('t', 9_000);
            await Framing.WriteAsync(s1, Message.Create(MessageTypes.AuthLogin, new AuthLoginPayload(hugeToken), "sec12a").ToJson());
            var r1 = await ReadMessageAsync(s1, 3000);
            if (r1 == null || !IsError(r1, ErrorCodes.BadPayload)) return false;

            // Xác minh trực tiếp bộ lọc độ dài tên (>20 ký tự) trên chế độ --dev qua CHECK_USERNAME
            using var tcp2 = await ConnectAsync(host, port);
            var s2 = tcp2.GetStream();
            await Framing.WriteAsync(s2, Message.Create(MessageTypes.CheckUsername, new { username = new string('u', 25) }, "sec12b").ToJson());
            var r2 = await ReadMessageAsync(s2, 3000);
            if (r2 == null || !IsError(r2, ErrorCodes.BadPayload)) return false;

            // Phiên --dev (khách ẩn danh, DbAccountId == null) bị chặn sớm ở PROFILE_UNAVAILABLE;
            // phiên tài khoản thật sẽ bị chặn ở BAD_PAYLOAD
            using var tcp3 = await ConnectAsync(host, port);
            var s3 = tcp3.GetStream();
            if (!await HelloDevAsync(s3, "SecUser12")) return false;
            await Framing.WriteAsync(s3, Message.Create(MessageTypes.FriendAdd, new FriendAddPayload(new string('u', 25)), "sec12c").ToJson());
            var r3 = await ReadMessageAsync(s3, 3000);
            return r3 != null && (IsError(r3, ErrorCodes.BadPayload) || IsError(r3, ErrorCodes.ProfileUnavailable));
        });

        // SEC9-13: Brute-force Auth 5 lần sai liên tiếp (bỏ qua nếu Server không có FIREBASE_API_KEY)
        await RunCase("SEC9-13", "Brute-force Auth 5 lần sai bị ngắt kết nối", async () =>
        {
            using var tcp = await ConnectAsync(host, port);
            var s = tcp.GetStream();
            for (int i = 1; i <= Protocol.MaxAuthFailures; i++)
            {
                await Framing.WriteAsync(s, Message.Create(MessageTypes.AuthLogin, new AuthLoginPayload($"bad-token-{i}"), $"sec13-{i}").ToJson());
                var resp = await ReadMessageAsync(s, 4000);
                if (resp == null) return true;
                if (IsError(resp, ErrorCodes.AuthUnavailable)) return null; // chưa cấu hình Firebase key
            }
            return await ExpectClosedAsync(s, 2000);
        });

        // SEC9-14: Đua 2 lệnh JOIN_ROOM liên tiếp vào 2 phòng khác nhau (SEC-03)
        await RunCase("SEC9-14", "Gửi 2 JOIN_ROOM liên tiếp vào 2 phòng chỉ chấp nhận 1 phòng", async () =>
        {
            using var tcpA = await ConnectAsync(host, port);
            using var tcpB = await ConnectAsync(host, port);
            using var tcpR = await ConnectAsync(host, port);
            var sA = tcpA.GetStream();
            var sB = tcpB.GetStream();
            var sR = tcpR.GetStream();

            if (!await HelloDevAsync(sA, "SecHostA")) return false;
            if (!await HelloDevAsync(sB, "SecHostB")) return false;
            if (!await HelloDevAsync(sR, "SecRacer")) return false;

            string? codeA = await CreateRoomAsync(sA);
            string? codeB = await CreateRoomAsync(sB);
            if (codeA == null || codeB == null) return false;

            await Framing.WriteAsync(sR, Message.Create(MessageTypes.JoinRoom, new JoinRoomPayload(codeA), "r1").ToJson());
            await Framing.WriteAsync(sR, Message.Create(MessageTypes.JoinRoom, new JoinRoomPayload(codeB), "r2").ToJson());

            int ackCount = 0;
            int alreadyCount = 0;
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline && (ackCount + alreadyCount) < 2)
            {
                var msg = await ReadMessageAsync(sR, 2000);
                if (msg == null) break;
                if (msg.Type == MessageTypes.Ack && msg.ReqId is "r1" or "r2") ackCount++;
                else if (msg.Type == MessageTypes.Error && msg.ReqId is "r1" or "r2")
                {
                    var err = msg.ReadPayload<ErrorPayload>();
                    if (err?.Code == ErrorCodes.AlreadyInRoom) alreadyCount++;
                }
            }
            return ackCount == 1 && alreadyCount == 1;
        });

        // SEC9-15: Flood PING vượt rate-limit phải bị chặn/ngắt, Server vẫn phục vụ client khỏe mạnh
        await RunCase("SEC9-15", "Flood 100 PING < 1s bị chặn/ngắt, Server vẫn khỏe", async () =>
        {
            using var spam = await ConnectAsync(host, port);
            var sSpam = spam.GetStream();
            bool throttledOrClosed = false;

            try
            {
                for (int i = 0; i < 100; i++)
                    await Framing.WriteAsync(sSpam, Message.Create(MessageTypes.Ping, null, $"p{i}").ToJson());

                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    var resp = await ReadMessageAsync(sSpam, 1000);
                    if (resp == null || IsError(resp, ErrorCodes.TooManyAttempts))
                    {
                        throttledOrClosed = true;
                        break;
                    }
                }
            }
            catch (IOException) { throttledOrClosed = true; }
            catch (SocketException) { throttledOrClosed = true; }

            // Kiểm chứng server vẫn đáp ứng client bình thường
            using var okClient = await ConnectAsync(host, port);
            var sOk = okClient.GetStream();
            bool serverHealthy = await HelloDevAsync(sOk, "SecHealthy");
            return throttledOrClosed && serverHealthy;
        });

        Console.WriteLine($"=== KẾT QUẢ sec9: {passed} PASS | {failed} FAIL | {skipped} SKIP ===");
        return failed;
    }

    static async Task<TcpClient> ConnectAsync(string host, int port)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var cts = new CancellationTokenSource(3000);
        await tcp.ConnectAsync(host, port, cts.Token);
        return tcp;
    }

    static async Task<Message?> ReadMessageAsync(NetworkStream s, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var json = await Framing.ReadAsync(s, cts.Token);
            return json == null ? null : Message.Parse(json);
        }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }
    }

    static async Task<bool> ExpectClosedAsync(NetworkStream s, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var buf = new byte[1];
            int n = await s.ReadAsync(buf, cts.Token);
            return n == 0;
        }
        catch (IOException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    static async Task<bool> HelloDevAsync(NetworkStream s, string name)
    {
        await Framing.WriteAsync(s, Message.Create(MessageTypes.Hello, new HelloPayload(name, null, DefaultMapVersion), "hi").ToJson());
        var resp = await ReadMessageAsync(s, 3000);
        return resp?.Type == MessageTypes.Welcome;
    }

    static async Task<string?> CreateRoomAsync(NetworkStream s)
    {
        await Framing.WriteAsync(s, Message.Create(MessageTypes.CreateRoom, null, "cr").ToJson());
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var resp = await ReadMessageAsync(s, 2000);
            if (resp == null) return null;
            if (resp.Type == MessageTypes.Ack && resp.ReqId == "cr")
                return resp.ReadPayload<AckPayload>()?.RoomCode;
        }
        return null;
    }

    static bool IsError(Message msg, string expectedCode) =>
        msg.Type == MessageTypes.Error && msg.ReadPayload<ErrorPayload>()?.Code == expectedCode;
}