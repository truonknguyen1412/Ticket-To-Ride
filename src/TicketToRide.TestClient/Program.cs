using System.Net.Http.Json;
using System.Text.Json;
using TicketToRide.ClientCore;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Enums;

// Cách dùng:
//   logic     [đường_dẫn_map.json]
//             Kiểm thử logic trò chơi cục bộ (khởi tạo, rút thẻ, chiếm tuyến, vé, tính điểm, bot chơi hết ván).
//   auth      <host> <port> <firebaseApiKey> <email> <password> [username]
//             Kiểm thử 6 luồng xác thực với server thật (server chạy bình thường, có FIREBASE_API_KEY).
//             Có [username] thì nếu email chưa có tài khoản Firebase sẽ tự đăng ký mới.
//   rooms     [host] [port]
//             Kịch bản phòng chơi cũ (server phải chạy với cờ --dev vì dùng HELLO không xác thực).
//   multiroom [host] [port]
//             Kiểm thử 2 phòng / 4 client chạy song song (server phải chạy với cờ --dev).
//   map       [đường_dẫn_map.json]
//             Kiểm tra tính hợp lệ của dữ liệu bản đồ.

Console.OutputEncoding = System.Text.Encoding.UTF8;
using var http = new HttpClient();
var failed = 0;

if (args.Length == 0 || args[0] is "-h" or "--help") { Usage(); return; }

switch (args[0])
{
    case "logic": LogicScenario(args); break;
    case "auth": await AuthScenario(args); break;
    case "rooms": await RoomsScenario(args); break;
    case "multiroom": await MultiRoomScenario(args); break;
    case "match": await MatchScenario(args); break;
    case "map": MapScenario(args); break;
    case "net8": failed += await TicketToRide.TestClient.NetworkStage8Scenario.RunAsync(args); break;
    case "sec9": failed += await TicketToRide.TestClient.SecurityStage9Scenario.RunAsync(args); break;
    default: Usage(); return;
}

Environment.ExitCode = failed == 0 ? 0 : 1;
return;

// ======================================================================= tiện ích chung

static bool TryParsePort(string raw, out int port) =>
    int.TryParse(raw, out port) && port is > 0 and <= 65535;

static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000, int pollMs = 50)
{
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
        if (condition()) return true;
        await Task.Delay(pollMs);
    }
    return condition();
}

static async Task SafeCleanupAsync(bool leaveRoom, params GameClient[] clients)
{
    if (leaveRoom)
    {
        await Task.WhenAll(clients.Select(async c =>
        {
            try { await c.LeaveRoomAsync(); } catch { }
        }));
    }

    await Task.WhenAll(clients.Select(async c =>
    {
        try { await c.DisconnectAsync(); }
        catch { }
        finally { c.Dispose(); }
    }));
}

// ======================================================================= xác thực

async Task AuthScenario(string[] a)
{
    if (a.Length < 6 || !TryParsePort(a[2], out var port)) { Usage(); return; }
    var host = a[1];
    var apiKey = a[3];
    var email = a[4];
    var password = a[5];
    var username = a.Length > 6 ? a[6] : null;

    Section("1. QUÊN MẬT KHẨU (AUTH_FORGOT, không cần đăng nhập)");
    using (var f = new GameClient())
    {
        await f.ConnectAnonymousAsync(host, port);
        await Expect("email sai định dạng", ErrorCodes.EmailInvalid, () => f.ForgotPasswordAsync("khong-phai-email"));
        try { Console.WriteLine($"  [DUNG] server báo: {await f.ForgotPasswordAsync(email)}"); }
        catch (ServerErrorException e) { Console.WriteLine($"  [SAI]  {e.Code}: {e.Message}"); failed++; }
        await Expect("xin lại ngay trong 60 giây", ErrorCodes.Cooldown, () => f.ForgotPasswordAsync(email));
    }

    Section("2. CHẶN KHI CHƯA ĐĂNG NHẬP / TOKEN GIẢ");
    using (var x = new GameClient())
    {
        await x.ConnectAnonymousAsync(host, port);
        await Expect("tạo phòng khi chưa đăng nhập", ErrorCodes.AuthRequired, () => x.CreateRoomAsync());
        await Expect("đăng nhập bằng idToken giả", ErrorCodes.TokenInvalid, () => x.LoginAsync("abc.def.ghi"));
    }

    Section("3. ĐĂNG NHẬP / ĐĂNG KÝ (idToken Firebase -> token phiên của server)");
    var idToken = await FirebaseAsync(apiKey, "signInWithPassword", email, password);
    var isNew = false;
    if (idToken == null && username != null)
    {
        Console.WriteLine("  Chưa có tài khoản Firebase, đăng ký mới...");
        idToken = await FirebaseAsync(apiKey, "signUp", email, password);
        isNew = idToken != null;
    }
    if (idToken == null) { Console.WriteLine("  Không lấy được idToken từ Firebase, dừng."); failed++; return; }

    var a1 = new GameClient();
    var b = new GameClient();
    try
    {
        a1.MessageReceived += m => Console.WriteLine($"    [máy A nhận] {m.Type} {m.Payload}");
        await a1.ConnectAnonymousAsync(host, port);
        var w1 = isNew ? await a1.RegisterAsync(idToken, username!) : await a1.LoginAsync(idToken);
        var shortId = w1.PlayerId.Length >= 8 ? w1.PlayerId[..8] : w1.PlayerId;
        Console.WriteLine($"  [DUNG] {(isNew ? "Đăng ký" : "Đăng nhập")} thành công: tên \"{w1.PlayerName}\", playerId {shortId}, token sống {w1.ExpiresInSeconds}s");
        Console.WriteLine($"  Phòng tạo thử bằng phiên này: {await a1.CreateRoomAsync()}");

        using (var y = new GameClient())
        {
            await y.ConnectAnonymousAsync(host, port);
            await Expect("đăng ký lại tài khoản đã có", ErrorCodes.AccountExists, () => y.RegisterAsync(idToken, "trung-ten"));
        }

        Section("4. ĐĂNG NHẬP LẦN 2 CÙNG TÀI KHOẢN: XOAY TOKEN, ĐÁ MÁY CŨ");
        await b.ConnectAnonymousAsync(host, port);
        var w2 = await b.LoginAsync(idToken);
        Console.WriteLine(w2.ResumeToken != w1.ResumeToken
            ? "  [DUNG] token mới khác token cũ"
            : "  [SAI]  token không được xoay");
        if (w2.ResumeToken == w1.ResumeToken) failed++;

        using (var r1 = new GameClient())
        {
            await Expect("nối lại bằng token cũ của máy A", ErrorCodes.ResumeRejected, () => r1.ResumeAsync(host, port, w1.ResumeToken));
        }
        a1.Dispose();

        Section("5. NỐI LẠI BẰNG TOKEN MỚI VÀ ĐĂNG XUẤT");
        b.Dispose();
        await Task.Delay(200);
        using (var b2 = new GameClient())
        {
            await b2.ResumeAsync(host, port, w2.ResumeToken);
            Console.WriteLine($"  [DUNG] nối lại bằng resumeToken thành công: tên \"{b2.PlayerName}\"");

            await b2.LogoutAsync();
            Console.WriteLine("  [DUNG] đã gửi AUTH_LOGOUT");
        }

        using (var b3 = new GameClient())
        {
            await Expect("nối lại sau khi đăng xuất", ErrorCodes.ResumeRejected, () => b3.ResumeAsync(host, port, w2.ResumeToken));
        }

        Section("6. CHẶN DÒ TÀI KHOẢN (5 LẦN SAI -> ĐÓNG KẾT NỐI)");
        using (var z = new GameClient())
        {
            await z.ConnectAnonymousAsync(host, port);
            var closed = false;
            for (int i = 1; i <= Protocol.MaxAuthFailures + 1 && !closed; i++)
            {
                try { await z.LoginAsync("token-gia-" + i); }
                catch (ServerErrorException e) { Console.WriteLine($"    lần {i}: {e.Code}"); }
                catch (Exception e) { closed = true; Console.WriteLine($"    lần {i}: kết nối đã bị server đóng ({e.GetType().Name})"); }
            }
            Console.WriteLine(closed ? "  [DUNG] server đã đóng kết nối" : "  [SAI]  server không đóng kết nối");
            if (!closed) failed++;
        }
    }
    finally
    {
        a1.Dispose();
        b.Dispose();
    }

    Console.WriteLine();
    Console.WriteLine(failed == 0 ? "KẾT QUẢ: TẤT CẢ BƯỚC ĐẠT" : $"KẾT QUẢ: {failed} bước SAI, xem log ở cửa sổ server");
}

async Task Expect(string what, string expectedCode, Func<Task> act)
{
    try
    {
        await act();
        Console.WriteLine($"  [SAI]  {what}: lẽ ra phải bị từ chối {expectedCode}");
        failed++;
    }
    catch (ServerErrorException e) when (e.Code == expectedCode)
    {
        Console.WriteLine($"  [DUNG] {what}: server từ chối {e.Code} ({e.Message})");
    }
    catch (Exception e)
    {
        Console.WriteLine($"  [SAI]  {what}: nhận {e.GetType().Name} \"{e.Message}\", mong đợi {expectedCode}");
        failed++;
    }
}

async Task<string?> FirebaseAsync(string apiKey, string method, string email, string password)
{
    var url = $"https://identitytoolkit.googleapis.com/v1/accounts:{method}?key={Uri.EscapeDataString(apiKey)}";
    using var r = await http.PostAsJsonAsync(url, new { email, password, returnSecureToken = true });
    var json = await r.Content.ReadAsStringAsync();
    if (!r.IsSuccessStatusCode)
    {
        Console.WriteLine($"  Firebase {method} lỗi: {json}");
        return null;
    }
    using var doc = JsonDocument.Parse(json);
    return doc.RootElement.GetProperty("idToken").GetString();
}

void Section(string title) => Console.WriteLine($"\n=== {title} ===");

// ======================================================================= phòng chơi (cũ)

async Task RoomsScenario(string[] a)
{
    // Kiểm thử dòng 12/13/20: hai client kết nối, tạo phòng, vào phòng, sẵn sàng, bắt đầu.
    var host = a.Length > 1 ? a[1] : "127.0.0.1";
    var port = 5000;
    if (a.Length > 2 && !TryParsePort(a[2], out port)) { Usage(); return; }

    var p1 = new GameClient();
    var p2 = new GameClient();
    var p3 = new GameClient();
    try
    {
        p1.MessageReceived += m => Console.WriteLine($"[Tuan nhận] {m.Type}");
        p2.MessageReceived += m => Console.WriteLine($"[Phuc nhận] {m.Type}");

        await p1.ConnectAsync(host, port, "Tuan");
        await p2.ConnectAsync(host, port, "Phuc");
        Console.WriteLine("Hai client đã kết nối (HELLO/WELCOME ok)");

        var code = await p1.CreateRoomAsync();
        Console.WriteLine($"Tuan tạo phòng {code}");

        await p2.JoinRoomAsync(code);
        await p2.SetReadyAsync(true);
        await p1.StartGameAsync();
        Console.WriteLine("Phòng đã sang IN_GAME");

        // Các ca lỗi
        try { await p2.JoinRoomAsync(code); Console.WriteLine("  [SAI] Vào phòng lần 2 không bị từ chối"); failed++; }
        catch (ServerErrorException e) { Console.WriteLine($"Vào phòng lần 2 bị từ chối đúng: {e.Code}"); }

        await p3.ConnectAsync(host, port, "Quang");
        try { await p3.JoinRoomAsync("000000"); Console.WriteLine("  [SAI] Mã phòng sai không bị từ chối"); failed++; }
        catch (ServerErrorException e) { Console.WriteLine($"Mã phòng sai bị từ chối đúng: {e.Code}"); }
        try { await p3.JoinRoomAsync(code); Console.WriteLine("  [SAI] Phòng đã vào ván không bị từ chối"); failed++; }
        catch (ServerErrorException e) { Console.WriteLine($"Phòng đã vào ván bị từ chối đúng: {e.Code}"); }

        await Task.Delay(500);
        Console.WriteLine("Xong");
    }
    finally
    {
        await SafeCleanupAsync(leaveRoom: false, p1, p2, p3);
    }
}

// ======================================================================= kiểm thử đa phòng đồng thời (E2E)

async Task MultiRoomScenario(string[] a)
{
    var host = a.Length > 1 ? a[1] : "127.0.0.1";
    var port = 5000;
    if (a.Length > 2 && !TryParsePort(a[2], out port)) { Usage(); return; }

    Section("KIỂM THỬ END-TO-END ĐA PHÒNG SONG SONG (2 PHÒNG / 4 CLIENT)");

    var a1 = new GameClient();
    var a2 = new GameClient();
    var b1 = new GameClient();
    var b2 = new GameClient();

    var snapLock = new object();
    var roomCodesA = new HashSet<string>();
    var roomCodesB = new HashSet<string>();
    JsonElement? snapA1 = null, snapA2 = null, snapB1 = null, snapB2 = null;

    a1.RoomUpdated += r => { if (r.RoomCode != null) lock (snapLock) roomCodesA.Add(r.RoomCode); };
    a2.RoomUpdated += r => { if (r.RoomCode != null) lock (snapLock) roomCodesA.Add(r.RoomCode); };
    b1.RoomUpdated += r => { if (r.RoomCode != null) lock (snapLock) roomCodesB.Add(r.RoomCode); };
    b2.RoomUpdated += r => { if (r.RoomCode != null) lock (snapLock) roomCodesB.Add(r.RoomCode); };

    a1.GameSnapshotUpdated += s => { lock (snapLock) snapA1 = s.Clone(); };
    a2.GameSnapshotUpdated += s => { lock (snapLock) snapA2 = s.Clone(); };
    b1.GameSnapshotUpdated += s => { lock (snapLock) snapB1 = s.Clone(); };
    b2.GameSnapshotUpdated += s => { lock (snapLock) snapB2 = s.Clone(); };

    JsonElement? ReadSnap(Func<JsonElement?> getter) { lock (snapLock) return getter(); }

    static List<string> FirstPendingTicket(JsonElement snap, string? myPlayerId)
    {
        var list = new List<string>();
        if (snap.TryGetProperty("players", out var players) && players.ValueKind == JsonValueKind.Array)
        {
            foreach (var pl in players.EnumerateArray())
            {
                if (pl.TryGetProperty("playerId", out var pid)
                    && string.Equals(pid.GetString(), myPlayerId, StringComparison.OrdinalIgnoreCase)
                    && pl.TryGetProperty("pendingTickets", out var arr)
                    && arr.ValueKind == JsonValueKind.Array
                    && arr.GetArrayLength() > 0)
                {
                    if (arr[0].TryGetProperty("ticketCode", out var codeEl) && codeEl.GetString() is string tc)
                        list.Add(tc);
                    break;
                }
            }
        }
        return list;
    }

    static string? ReadTurnPlayerId(JsonElement? snap)
    {
        if (snap.HasValue && snap.Value.TryGetProperty("currentTurnPlayerId", out var el))
            return el.GetString();
        return null;
    }

    try
    {
        await a1.ConnectAsync(host, port, "PhongA_Chu");
        await a2.ConnectAsync(host, port, "PhongA_Khach");
        await b1.ConnectAsync(host, port, "PhongB_Chu");
        await b2.ConnectAsync(host, port, "PhongB_Khach");
        Console.WriteLine("  [DUNG] 4 client đã kết nối thành công tới Server.");

        var codeA = await a1.CreateRoomAsync();
        var codeB = await b1.CreateRoomAsync();
        Console.WriteLine($"  [DUNG] Tạo đồng thời 2 phòng độc lập: Phòng A = {codeA}, Phòng B = {codeB}");
        if (codeA == codeB) { Console.WriteLine("  [SAI]  Hai phòng bị trùng mã!"); failed++; }

        await a2.JoinRoomAsync(codeA);
        await b2.JoinRoomAsync(codeB);
        await a2.SetReadyAsync(true);
        await b2.SetReadyAsync(true);

        await Task.WhenAll(a1.StartGameAsync(), b1.StartGameAsync());

        bool bothStarted = await WaitUntilAsync(() =>
            ReadSnap(() => snapA1).HasValue &&
            ReadSnap(() => snapA2).HasValue &&
            ReadSnap(() => snapB1).HasValue &&
            ReadSnap(() => snapB2).HasValue);

        Console.WriteLine(bothStarted
            ? "  [DUNG] Cả 2 phòng đều chuyển sang IN_GAME và nhận GameSnapshot riêng biệt."
            : "  [SAI]  Thiếu GameSnapshot khởi tạo ở một trong hai phòng.");
        if (!bothStarted) { failed++; return; }

        // Chọn vé ban đầu song song ở cả 2 phòng
        var tA1 = FirstPendingTicket(ReadSnap(() => snapA1)!.Value, a1.PlayerId);
        var tA2 = FirstPendingTicket(ReadSnap(() => snapA2)!.Value, a2.PlayerId);
        var tB1 = FirstPendingTicket(ReadSnap(() => snapB1)!.Value, b1.PlayerId);
        var tB2 = FirstPendingTicket(ReadSnap(() => snapB2)!.Value, b2.PlayerId);
        if (tA1.Count == 0 || tA2.Count == 0 || tB1.Count == 0 || tB2.Count == 0)
        {
            Console.WriteLine("  [SAI]  Thiếu danh sách pendingTickets ở ít nhất một client.");
            failed++;
            return;
        }

        long verStartA = a1.CurrentStateVersion;
        long verStartB = b1.CurrentStateVersion;

        await Task.WhenAll(
            a1.KeepTicketsAsync(tA1),
            a2.KeepTicketsAsync(tA2),
            b1.KeepTicketsAsync(tB1),
            b2.KeepTicketsAsync(tB2)
        );

        await WaitUntilAsync(() =>
            a1.CurrentStateVersion >= verStartA + 2 &&
            b1.CurrentStateVersion >= verStartB + 2 &&
            !string.IsNullOrEmpty(ReadTurnPlayerId(ReadSnap(() => snapA1))) &&
            !string.IsNullOrEmpty(ReadTurnPlayerId(ReadSnap(() => snapB1))));

        // Thực hiện 1 lượt rút bài ở Phòng A và 1 lượt rút bài ở Phòng B song song
        var curA = ReadTurnPlayerId(ReadSnap(() => snapA1));
        var curB = ReadTurnPlayerId(ReadSnap(() => snapB1));
        var actorA = string.Equals(curA, a1.PlayerId, StringComparison.OrdinalIgnoreCase) ? a1 : a2;
        var actorB = string.Equals(curB, b1.PlayerId, StringComparison.OrdinalIgnoreCase) ? b1 : b2;

        long verBeforeDrawA = a1.CurrentStateVersion;
        long verBeforeDrawB = b1.CurrentStateVersion;

        await Task.WhenAll(actorA.DrawDeckCardAsync(), actorB.DrawDeckCardAsync());

        await WaitUntilAsync(() =>
            a1.CurrentStateVersion > verBeforeDrawA &&
            b1.CurrentStateVersion > verBeforeDrawB);

        long verA = a1.CurrentStateVersion;
        long verB = b1.CurrentStateVersion;
        bool noRoomLeak;
        lock (snapLock)
        {
            noRoomLeak = roomCodesA.Count > 0 && roomCodesA.All(c => c == codeA)
                      && roomCodesB.Count > 0 && roomCodesB.All(c => c == codeB);
        }

        bool isolated = verA >= 3 && verB >= 3
            && a1.CurrentRoom?.RoomCode == codeA && a2.CurrentRoom?.RoomCode == codeA
            && b1.CurrentRoom?.RoomCode == codeB && b2.CurrentRoom?.RoomCode == codeB
            && noRoomLeak;

        Console.WriteLine(isolated
            ? $"  [DUNG] Cô lập trạng thái chuẩn xác: Phòng {codeA} (StateVer={verA}), Phòng {codeB} (StateVer={verB}), không rò rỉ gói tin."
            : $"  [SAI]  Sai lệch trạng thái giữa 2 phòng (verA={verA}, verB={verB}, noRoomLeak={noRoomLeak}).");
        if (!isolated) failed++;
    }
    finally
    {
        await SafeCleanupAsync(leaveRoom: true, a1, a2, b1, b2);
    }

    Console.WriteLine();
    Console.WriteLine(failed == 0
        ? "KẾT QUẢ E2E ĐA PHÒNG: TẤT CẢ CA KIỂM THỬ ĐẠT 100%"
        : $"KẾT QUẢ E2E ĐA PHÒNG: {failed} ca SAI");
}

// ======================================================================= kiểm thử bản đồ & logic
// ======================================================================= một ván thử nghiệm qua server

async Task MatchScenario(string[] a)
{
    var host = a.Length > 1 ? a[1] : "127.0.0.1";
    var port = a.Length > 2 ? int.Parse(a[2]) : 5000;

    Section("MỘT VÁN THỬ NGHIỆM QUA SERVER (2 CLIENT TỐI THIỂU)");

    var p1 = new GameClient();
    var p2 = new GameClient();
    JsonElement? snap1 = null, snap2 = null;
    JsonElement? ended1 = null, ended2 = null;
    bool gotEnded1 = false, gotEnded2 = false;

    p1.GameSnapshotUpdated += s => snap1 = s.Clone();
    p2.GameSnapshotUpdated += s => snap2 = s.Clone();
    p1.GameEnded += p => { ended1 = p; gotEnded1 = true; };
    p2.GameEnded += p => { ended2 = p; gotEnded2 = true; };

    async Task LeaveQuietly(GameClient c)
    {
        try { await c.LeaveRoomAsync(); } catch { }
        try { await c.DisconnectAsync(); } catch { }
    }

    static List<string> FirstPendingTicket(JsonElement snap, string? myId)
    {
        var list = new List<string>();
        if (myId == null || !snap.TryGetProperty("players", out var players) || players.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var p in players.EnumerateArray())
        {
            if (p.TryGetProperty("playerId", out var idEl) && idEl.GetString() == myId
                && p.TryGetProperty("pendingTickets", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0
                && arr[0].TryGetProperty("ticketCode", out var codeEl) && codeEl.GetString() is string tc)
            {
                list.Add(tc);
                break;
            }
        }
        return list;
    }

    try
    {
        await p1.ConnectAsync(host, port, "Match_Chu");
        await p2.ConnectAsync(host, port, "Match_Khach");
        var code = await p1.CreateRoomAsync();
        await p2.JoinRoomAsync(code);
        await p2.SetReadyAsync(true);
        await p1.StartGameAsync();
        await Task.Delay(400);

        bool started = snap1.HasValue && snap2.HasValue;
        Console.WriteLine(started
            ? $"  [DUNG] Phòng {code} bắt đầu ván, cả 2 client nhận GameSnapshot."
            : "  [SAI]  Thiếu GameSnapshot khởi tạo.");
        if (!started) { failed++; return; }

        // 1. Chọn vé ban đầu (mỗi người giữ 1 vé)
        foreach (var (name, c, s) in new[] { ("P1", p1, snap1!.Value), ("P2", p2, snap2!.Value) })
        {
            var tickets = FirstPendingTicket(s, c.PlayerId);
            if (tickets.Count == 0)
            {
                Console.WriteLine($"  [SAI]  {name} không có vé chờ trong snapshot (playerId={c.PlayerId}).");
                failed++;
                return;
            }
            await c.KeepTicketsAsync(tickets);
        }
        await Task.Delay(300);
        Console.WriteLine("  [DUNG] Cả 2 người chọn vé nhiệm vụ ban đầu.");

        // 2. Hành động sai lượt phải bị server từ chối
        var cur = snap1!.Value.GetProperty("currentTurnPlayerId").GetString();
        var actor = cur == p1.PlayerId ? p1 : p2;
        var other = ReferenceEquals(actor, p1) ? p2 : p1;
        await Expect("người KHÔNG có lượt rút bài", "NOT_YOUR_TURN", () => other.DrawDeckCardAsync());

        // 3. Người có lượt rút 2 lá từ chồng bài úp
        long before = actor.CurrentStateVersion;
        await actor.DrawDeckCardAsync();
        await actor.DrawDeckCardAsync();
        await Task.Delay(300);
        bool advanced = actor.CurrentStateVersion > before && other.CurrentStateVersion == actor.CurrentStateVersion;
        Console.WriteLine(advanced
            ? $"  [DUNG] Rút 2 lá hợp lệ, stateVersion tăng {before} -> {actor.CurrentStateVersion}, hai client đồng bộ."
            : $"  [SAI]  stateVersion lệch (actor={actor.CurrentStateVersion}, other={other.CurrentStateVersion}, trước={before}).");
        if (!advanced) failed++;

        // 4. Sau khi rút đủ 2 lá thì hết lượt: người vừa rút không được rút tiếp
        await Expect("rút thêm khi đã hết lượt", "NOT_YOUR_TURN", () => actor.DrawDeckCardAsync());

        // 5. Một người rời giữa ván -> người còn lại thắng do đối thủ bỏ cuộc
        await other.LeaveRoomAsync();
        for (int i = 0; i < 20 && !gotEnded1 && !gotEnded2; i++) await Task.Delay(100);
        var winnerSide = ReferenceEquals(actor, p1) ? ended1 : ended2;
        bool gotResults = (ReferenceEquals(actor, p1) ? gotEnded1 : gotEnded2) && winnerSide.HasValue
            && winnerSide.Value.ValueKind == JsonValueKind.Object
            && winnerSide.Value.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array && rs.GetArrayLength() >= 2;
        Console.WriteLine(gotResults
            ? "  [DUNG] Người ở lại nhận GAME_ENDED kèm bảng kết quả (đối thủ rời trận = bỏ cuộc)."
            : "  [SAI]  Không nhận được GAME_ENDED có bảng kết quả sau khi đối thủ rời.");
        if (!gotResults) failed++;
    }
    finally
    {
        await LeaveQuietly(p1);
        await LeaveQuietly(p2);
    }

    Console.WriteLine();
    Console.WriteLine(failed == 0
        ? "KẾT QUẢ VÁN THỬ NGHIỆM: TẤT CẢ CA ĐẠT 100%"
        : $"KẾT QUẢ VÁN THỬ NGHIỆM: {failed} ca SAI");
}
void MapScenario(string[] a)
{
    var m = MapData.Load(a.Length > 1 ? a[1] : null);
    Section($"BẢN ĐỒ (version {m.MapVersion})");
    var errs = MapValidator.Validate(m);
    foreach (var e in errs) Console.WriteLine($"  [SAI]  {e}");
    failed += errs.Count;
    Console.WriteLine($"  {m.Cities.Count} thành phố, {m.Routes.Count} tuyến, " +
        $"tổng {m.Routes.Sum(r => (int)r.RouteLength)} toa, " +
        $"{m.Routes.Count(r => r.IsGrayRoute())} tuyến xám, " +
        $"tổng điểm tuyến {MapValidator.TotalPoints(m)}");
    if (errs.Count == 0) Console.WriteLine("  [DUNG] dữ liệu bản đồ hợp lệ");
}

void LogicScenario(string[] a)
{
    var map = MapData.Load(a.Length > 1 ? a[1] : null);
    var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
    var gs = GameSetup.Create(map, ids, new[] { "Red", "Blue", "Green" }, new Random(1));
    void Check(string what, bool ok) { Console.WriteLine($"  [{(ok ? "DUNG" : "SAI")}] {what}"); if (!ok) failed++; }

    Section("KHỞI TẠO VÁN (3 người)");
    Check("3 người chơi, mỗi người 4 thẻ", gs.Players.Count == 3 && gs.Players.All(p => p.HandCards.Count == 4));
    Check("mỗi người có 3 vé chờ chọn", gs.Players.All(p => p.PendingTickets.Count == 3));
    Check("5 thẻ mở, có dưới 3 đầu máy", gs.FaceUpCards.Count == 5 && gs.FaceUpCards.Count(c => c.IsLocomotive) < 3);
    Check("chồng rút còn 110-12-5 = 93 (cộng chồng bỏ nếu lật lại)", gs.TrainCardDeck.Count + gs.TrainCardDiscardPile.Count == 93);
    int expectedTickets = map.DestinationTickets.Count - 9;
    Check($"chồng vé còn {map.DestinationTickets.Count}-9 = {expectedTickets}", gs.DestinationTicketDeck.Count == expectedTickets);
    Check($"{map.Routes.Count} tuyến, chưa tuyến nào có chủ", gs.Routes.Count == map.Routes.Count && gs.Routes.All(r => !r.IsClaimed()));
    Check("có người đi đầu hợp lệ", gs.Players.Any(p => p.MatchPlayerId == gs.CurrentPlayerId));

    DrawChecks(gs, Check);
    ClaimChecks(map, Check);
    TicketChecks(map, Check);
    EndGameChecks(map, Check);

    Console.WriteLine();
    Console.WriteLine(failed == 0
        ? "KẾT QUẢ LOGIC: TẤT CẢ CA KIỂM THỬ ĐẠT 100%"
        : $"KẾT QUẢ LOGIC: {failed} ca SAI");
}

void DrawChecks(GameState gs, Action<string, bool> check)
{
    var rng = new Random(2);
    Section("LUẬT RÚT THẺ TÀU");
    TrainCard Loco() => new TrainCard { CardId = Guid.NewGuid(), ColorCode = "LOCOMOTIVE", IsLocomotive = true };
    foreach (var p in gs.Players) { p.DestinationTickets.Add(p.PendingTickets[0]); p.PendingTickets.Clear(); }
    gs.IsSetupPhase = false;

    var first = gs.CurrentPlayerId;
    var other = gs.Players.First(p => p.MatchPlayerId != first).MatchPlayerId;
    check("người không có lượt bị từ chối", TrainCardRules.DrawFromDeck(gs, other, rng).ErrorCode == "NOT_YOUR_TURN");

    var hand0 = gs.GetCurrentPlayer().HandCards.Count;
    var r1 = TrainCardRules.DrawFromDeck(gs, first, rng);
    check("rút lần 1 từ chồng: được, chưa hết lượt", r1.Ok && !r1.TurnEnded && gs.CardsDrawnThisTurn == 1);
    var r2 = TrainCardRules.DrawFromDeck(gs, first, rng);
    check("rút lần 2: hết lượt, đổi người, tay thêm 2 thẻ",
        r2.Ok && r2.TurnEnded && gs.CurrentPlayerId != first && gs.CardsDrawnThisTurn == 0
        && gs.Players.First(p => p.MatchPlayerId == first).HandCards.Count == hand0 + 2);

    var cur = gs.CurrentPlayerId;
    gs.FaceUpCards[0] = Loco();
    var r3 = TrainCardRules.DrawFaceUp(gs, cur, 0, rng);
    check("lấy đầu máy mở ở lần đầu: hết lượt ngay", r3.Ok && r3.TurnEnded && gs.CurrentPlayerId != cur);
    check("thẻ mở vẫn đủ 5 lá", gs.FaceUpCards.Count == 5);

    cur = gs.CurrentPlayerId;
    gs.FaceUpCards[0] = Loco();
    TrainCardRules.DrawFromDeck(gs, cur, rng);
    var r4 = TrainCardRules.DrawFaceUp(gs, cur, 0, rng);
    check("lần rút thứ hai không được lấy đầu máy mở", r4.ErrorCode == "LOCOMOTIVE_NOT_ALLOWED" && gs.CardsDrawnThisTurn == 1);
    TrainCardRules.DrawFromDeck(gs, cur, rng);

    for (int i = 0; i < 3; i++) gs.FaceUpCards[i] = Loco();
    TrainCardRules.FixTooManyLocomotives(gs, rng);
    check("thẻ mở có từ 3 đầu máy: lật lại 5 lá, dưới 3 đầu máy",
        gs.FaceUpCards.Count == 5 && gs.FaceUpCards.Count(c => c.IsLocomotive) < 3);

    cur = gs.CurrentPlayerId;
    gs.TrainCardDiscardPile.AddRange(gs.TrainCardDeck);
    gs.TrainCardDeck.Clear();
    var total = gs.TrainCardDiscardPile.Count;
    var r5 = TrainCardRules.DrawFromDeck(gs, cur, rng);
    check("chồng rút hết: xáo chồng bỏ rồi rút được",
        r5.Ok && gs.TrainCardDiscardPile.Count == 0 && gs.TrainCardDeck.Count == total - 1);
    TrainCardRules.DrawFromDeck(gs, cur, rng);

    cur = gs.CurrentPlayerId;
    gs.TrainCardDeck.Clear();
    gs.TrainCardDiscardPile.Clear();
    check("hết sạch thẻ: báo NO_CARDS", TrainCardRules.DrawFromDeck(gs, cur, rng).ErrorCode == "NO_CARDS");
}

void ClaimChecks(MapData map, Action<string, bool> check)
{
    Section("LUẬT CHIẾM TUYẾN");
    var rng = new Random(3);
    TrainCard C(string col) => new TrainCard { CardId = Guid.NewGuid(), ColorCode = col, IsLocomotive = col == "LOCOMOTIVE" };
    GameState NewGame(int n)
    {
        var g = GameSetup.Create(map, Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList(),
            new[] { "Red", "Blue", "Green", "Yellow" }, rng);
        foreach (var p in g.Players) { p.DestinationTickets.Add(p.PendingTickets[0]); p.PendingTickets.Clear(); }
        g.IsSetupPhase = false;
        return g;
    }
    void Hand(Player p, params string[] colors) { p.HandCards.Clear(); p.HandCards.AddRange(colors.Select(C)); }
    List<Guid> Ids(Player p) => p.HandCards.Select(c => c.CardId).ToList();
    bool SamePair(Route x, Route y) =>
        (x.CityACode == y.CityACode && x.CityBCode == y.CityBCode) ||
        (x.CityACode == y.CityBCode && x.CityBCode == y.CityACode);
    bool Single(GameState g, Route r) => g.Routes.Count(x => SamePair(x, r)) == 1;
    Route Gray(GameState g) => g.Routes.First(r => r.IsGrayRoute() && r.RouteLength >= 2 && Single(g, r));
    string Col(Route r) => r.IsGrayRoute() ? "RED" : r.ColorCode!;
    ActionResult ClaimWith(GameState g, Player p, Route r)
    {
        Hand(p, Enumerable.Repeat(Col(r), r.RouteLength).ToArray());
        return RouteRules.TryClaim(g, p.MatchPlayerId, r.RouteCode, Ids(p));
    }
    (Route, Route) Dbl(GameState g)
    {
        var a = g.Routes.First(r => !Single(g, r) && r.ParallelIndex == 1);
        return (a, g.Routes.First(r => SamePair(r, a) && r.ParallelIndex == 2));
    }

    // --- các ca lỗi ---
    var g1 = NewGame(3);
    var me = g1.GetCurrentPlayer();
    var other = g1.Players.First(p => p != me);
    var gray = Gray(g1);
    var col = g1.Routes.First(r => !r.IsGrayRoute() && r.RouteLength >= 2 && Single(g1, r));
    int L = gray.RouteLength;

    Hand(me, Enumerable.Repeat("RED", L).ToArray());
    check("người không có lượt bị từ chối", RouteRules.TryClaim(g1, other.MatchPlayerId, gray.RouteCode, Ids(me)).ErrorCode == "NOT_YOUR_TURN");
    check("tuyến không tồn tại", RouteRules.TryClaim(g1, me.MatchPlayerId, "KHONG_CO", Ids(me)).ErrorCode == "ROUTE_NOT_FOUND");
    check("thẻ không có trong tay", RouteRules.TryClaim(g1, me.MatchPlayerId, gray.RouteCode,
        Enumerable.Range(0, L).Select(_ => Guid.NewGuid()).ToList()).ErrorCode == "CARDS_NOT_IN_HAND");
    check("sai số lượng thẻ", RouteRules.TryClaim(g1, me.MatchPlayerId, gray.RouteCode, new List<Guid>()).ErrorCode == "INVALID_CARD_COUNT");

    Hand(me, Enumerable.Repeat(col.ColorCode == "RED" ? "BLUE" : "RED", col.RouteLength).ToArray());
    check("tuyến có màu: sai màu bị từ chối", RouteRules.TryClaim(g1, me.MatchPlayerId, col.RouteCode, Ids(me)).ErrorCode == "WRONG_COLOR");

    Hand(me, new[] { "RED", "BLUE" }.Concat(Enumerable.Repeat("RED", L - 2)).ToArray());
    check("tuyến xám: trộn 2 màu bị từ chối", RouteRules.TryClaim(g1, me.MatchPlayerId, gray.RouteCode, Ids(me)).ErrorCode == "MIXED_COLORS");

    me.RemainingTrains = 1;
    Hand(me, Enumerable.Repeat("RED", L).ToArray());
    check("không đủ toa tàu", RouteRules.TryClaim(g1, me.MatchPlayerId, gray.RouteCode, Ids(me)).ErrorCode == "NOT_ENOUGH_TRAINS");
    me.RemainingTrains = 45;

    // --- chiếm thành công (đầu máy + 1 màu trên tuyến xám) ---
    var score0 = me.RouteScore; var disc0 = g1.TrainCardDiscardPile.Count;
    Hand(me, new[] { "LOCOMOTIVE" }.Concat(Enumerable.Repeat("BLUE", L - 1)).ToArray());
    var ok = RouteRules.TryClaim(g1, me.MatchPlayerId, gray.RouteCode, Ids(me));
    check("tuyến xám: đầu máy + 1 màu chiếm được, hết lượt",
        ok.Ok && ok.TurnEnded && gray.OwnerMatchPlayerId == me.MatchPlayerId && g1.CurrentPlayerId != me.MatchPlayerId);
    check("trừ toa, cộng điểm, thẻ sang chồng bỏ",
        me.RemainingTrains == 45 - L && me.RouteScore == score0 + RouteRules.PointsFor(L)
        && me.HandCards.Count == 0 && g1.TrainCardDiscardPile.Count == disc0 + L);
    var next = g1.GetCurrentPlayer();
    check("tuyến đã có chủ thì không chiếm được", ClaimWith(g1, next, gray).ErrorCode == "ROUTE_CLAIMED");

    // --- tuyến đôi ---
    var g3 = NewGame(3);
    var m3 = g3.GetCurrentPlayer();
    var (a3, b3) = Dbl(g3);
    check("tuyến đôi: nhánh 1 chiếm được", ClaimWith(g3, m3, a3).Ok);
    check("trận 3 người: nhánh 2 bị chặn", ClaimWith(g3, g3.GetCurrentPlayer(), b3).ErrorCode == "DOUBLE_ROUTE_BLOCKED");

    var g4 = NewGame(4);
    var m4 = g4.GetCurrentPlayer();
    var (a4, b4) = Dbl(g4);
    ClaimWith(g4, m4, a4);
    g4.CurrentPlayerId = m4.MatchPlayerId;
    check("trận 4 người: cùng một người không chiếm cả hai nhánh", ClaimWith(g4, m4, b4).ErrorCode == "DOUBLE_ROUTE_SAME_PLAYER");
    var o4 = g4.Players.First(p => p != m4);
    g4.CurrentPlayerId = o4.MatchPlayerId;
    check("trận 4 người: người khác chiếm được nhánh 2", ClaimWith(g4, o4, b4).Ok);

    // --- vòng cuối và rút dở lượt ---
    var g5 = NewGame(3);
    var m5 = g5.GetCurrentPlayer();
    var gr5 = Gray(g5);
    m5.RemainingTrains = gr5.RouteLength + 2;
    ClaimWith(g5, m5, gr5);
    check("còn 2 toa: bật vòng cuối", m5.RemainingTrains == 2 && g5.IsFinalRound);

    var g6 = NewGame(3);
    var m6 = g6.GetCurrentPlayer();
    TrainCardRules.DrawFromDeck(g6, m6.MatchPlayerId, rng);
    check("đã rút thẻ giữa lượt thì không chiếm tuyến được", ClaimWith(g6, m6, Gray(g6)).ErrorCode == "ACTION_ALREADY_TAKEN");
}

void TicketChecks(MapData map, Action<string, bool> check)
{
    Section("VÉ NHIỆM VỤ VÀ TÍNH ĐIỂM");
    var rng = new Random(4);
    GameState NewGame(int n) => GameSetup.Create(map, Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList(),
        new[] { "Red", "Blue", "Green", "Yellow" }, rng);
    Route Rt(GameState g, string a, string b, int i) =>
        g.Routes.First(r => r.CityACode == a && r.CityBCode == b && r.ParallelIndex == i);

    // --- chọn vé đầu ván ---
    var g = NewGame(3);
    var p0 = g.Players[0]; var p1 = g.Players[1]; var p2 = g.Players[2];
    check("đầu ván là pha chọn vé: chưa được rút thẻ",
        g.IsSetupPhase && TrainCardRules.DrawFromDeck(g, g.CurrentPlayerId, rng).ErrorCode == "SETUP_NOT_DONE");
    check("giữ 0 vé bị từ chối", TicketRules.KeepTickets(g, p0.MatchPlayerId, new List<string>()).ErrorCode == "MUST_KEEP_ONE");
    check("giữ vé không nằm trong 3 vé chờ bị từ chối",
        TicketRules.KeepTickets(g, p0.MatchPlayerId, new List<string> { "KHONG_CO" }).ErrorCode == "INVALID_TICKET");
    var k0 = TicketRules.KeepTickets(g, p0.MatchPlayerId, new List<string> { p0.PendingTickets[0].TicketCode });
    check("giữ 1 vé: được, chưa hết lượt, 2 vé còn lại vào chồng bỏ",
        k0.Ok && !k0.TurnEnded && p0.DestinationTickets.Count == 1 && p0.PendingTickets.Count == 0
        && g.DestinationTicketDiscardPile.Count == 2);
    TicketRules.KeepTickets(g, p1.MatchPlayerId, new List<string> { p1.PendingTickets[0].TicketCode });
    TicketRules.KeepTickets(g, p2.MatchPlayerId, new List<string> { p2.PendingTickets[0].TicketCode });
    check("mọi người đã chọn: hết pha chọn vé", !g.IsSetupPhase);

    // --- rút vé giữa ván ---
    var cur = g.GetCurrentPlayer();
    var oth = g.Players.First(p => p != cur);
    check("rút vé khi chưa tới lượt bị từ chối", TicketRules.DrawTickets(g, oth.MatchPlayerId, rng).ErrorCode == "NOT_YOUR_TURN");
    var deck0 = g.DestinationTicketDeck.Count;
    var d1 = TicketRules.DrawTickets(g, cur.MatchPlayerId, rng);
    check("rút 3 vé: được, chưa hết lượt, chưa được làm việc khác",
        d1.Ok && !d1.TurnEnded && cur.PendingTickets.Count == 3 && g.DestinationTicketDeck.Count == deck0 - 3
        && TrainCardRules.DrawFromDeck(g, cur.MatchPlayerId, rng).ErrorCode == "TICKETS_PENDING");
    var keep2 = cur.PendingTickets.Take(2).Select(t => t.TicketCode).ToList();
    var k1 = TicketRules.KeepTickets(g, cur.MatchPlayerId, keep2);
    check("giữ 2 trong 3 vé: được, hết lượt, trong tay có 3 vé",
        k1.Ok && k1.TurnEnded && cur.DestinationTickets.Count == 3 && g.CurrentPlayerId != cur.MatchPlayerId);

    var cur2 = g.GetCurrentPlayer();
    if (g.DestinationTicketDeck.Count > 2)
        g.DestinationTicketDeck.RemoveRange(2, g.DestinationTicketDeck.Count - 2);
    var disc = g.DestinationTicketDiscardPile.Count;
    var d2 = TicketRules.DrawTickets(g, cur2.MatchPlayerId, rng);
    check("chồng vé dưới 3 lá: xáo chồng bỏ về chồng rút rồi mới rút",
        d2.Ok && disc > 0 && g.DestinationTicketDiscardPile.Count == 0 && cur2.PendingTickets.Count == 3);
    TicketRules.KeepTickets(g, cur2.MatchPlayerId, new List<string> { cur2.PendingTickets[0].TicketCode });
    var cur3 = g.GetCurrentPlayer();
    g.DestinationTicketDeck.Clear(); g.DestinationTicketDiscardPile.Clear();
    check("hết sạch vé: báo NO_TICKETS", TicketRules.DrawTickets(g, cur3.MatchPlayerId, rng).ErrorCode == "NO_TICKETS");

    // --- vé hoàn thành và tuyến dài nhất ---
    var h = NewGame(3);
    var a = h.Players[0]; var b = h.Players[1];
    Rt(h, "HANOI", "NINHBINH", 1).SetOwner(a.MatchPlayerId);
    Rt(h, "NINHBINH", "THANHHOA", 1).SetOwner(a.MatchPlayerId);
    check("hai tuyến nối liền: Hà Nội tới Thanh Hóa đã nối", Scoring.IsConnected(h, a, "HANOI", "THANHHOA"));
    check("chưa nối tới Cà Mau", !Scoring.IsConnected(h, a, "HANOI", "CAMAU"));
    check("tuyến của người khác không giúp nối", !Scoring.IsConnected(h, b, "HANOI", "NINHBINH"));
    int expectLen = Rt(h, "HANOI", "NINHBINH", 1).RouteLength + Rt(h, "NINHBINH", "THANHHOA", 1).RouteLength;
    check("tuyến liên tục dài nhất = tổng hai tuyến nối nhau", Scoring.LongestTrail(h, a.MatchPlayerId) == expectLen);

    var h4 = NewGame(4);
    var q = h4.Players[0];
    var t1 = Rt(h4, "NINHBINH", "THANHHOA", 1); var t2 = Rt(h4, "NINHBINH", "THANHHOA", 2);
    t1.SetOwner(q.MatchPlayerId); t2.SetOwner(q.MatchPlayerId);
    check("sở hữu cả hai nhánh tuyến đôi: đi được qua cả hai nhánh", Scoring.LongestTrail(h4, q.MatchPlayerId) == 2 * t1.RouteLength);

    // --- điểm cuối trận ---
    var f = NewGame(3);
    var f0 = f.Players[0]; var f1 = f.Players[1];
    Rt(f, "HANOI", "NINHBINH", 1).SetOwner(f0.MatchPlayerId);
    Rt(f, "NINHBINH", "THANHHOA", 1).SetOwner(f0.MatchPlayerId);
    f0.RouteScore = 10; f1.RouteScore = 3;
    f0.DestinationTickets.Add(new DestinationTicket { TicketCode = "OK", CityACode = "HANOI", CityBCode = "THANHHOA", Points = 12 });
    f0.DestinationTickets.Add(new DestinationTicket { TicketCode = "FAIL", CityACode = "CAMAU", CityBCode = "HANOI", Points = 7 });
    f1.DestinationTickets.Add(new DestinationTicket { TicketCode = "FAIL2", CityACode = "CAMAU", CityBCode = "HANOI", Points = 5 });
    var res = Scoring.Compute(f);
    var r0 = res.First(x => x.MatchPlayerId == f0.MatchPlayerId);
    check("điểm cuối: 10 + vé xong 12 - vé hỏng 7 + thưởng tuyến dài 10 = 25",
        r0.Total == 25 && r0.CompletedTickets == 1 && r0.FailedTickets == 1 && r0.LongestRouteBonus == 10);
    check("người chưa có tuyến: 3 - 5 = -2, không có thưởng", res.First(x => x.MatchPlayerId == f1.MatchPlayerId).Total == -2);
    check("xếp hạng: 25 điểm đứng nhất, -2 điểm đứng cuối",
        res[0].MatchPlayerId == f0.MatchPlayerId && res[0].Place == 1 && res[^1].Total == -2 && res[^1].Place == 3);
}

void EndGameChecks(MapData map, Action<string, bool> check)
{
    Section("TRẢI QUA CẢ VÁN VÀ KẾT THÚC TRẬN");
    var rng0 = new Random(5);
    GameState New3() => GameSetup.Create(map, Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList(),
        new[] { "Red", "Blue", "Green" }, rng0);

    var fr = New3();
    foreach (var pl in fr.Players) { pl.DestinationTickets.Add(pl.PendingTickets[0]); pl.PendingTickets.Clear(); }
    fr.IsSetupPhase = false;
    var order = fr.Players.Select(pl => pl.MatchPlayerId).ToList();
    fr.CurrentPlayerId = order[0];
    fr.StartFinalRound();
    fr.EndTurn();
    check("hết lượt kích hoạt: vẫn còn đủ 3 lượt cuối", fr.IsFinalRound && fr.RemainingFinalTurns == 3 && !fr.IsGameEnded());
    fr.EndTurn(); fr.EndTurn();
    check("đã qua 2 lượt cuối: chưa kết thúc, tới lượt người kích hoạt", fr.RemainingFinalTurns == 1 && !fr.IsGameEnded() && fr.CurrentPlayerId == order[0]);
    fr.EndTurn();
    check("đủ 3 lượt cuối: ván kết thúc, có bảng kết quả", fr.IsGameEnded() && GameFlow.GetResults(fr) != null);
    check("ván đã kết thúc: không rút thẻ được", TrainCardRules.DrawFromDeck(fr, fr.CurrentPlayerId, rng0).ErrorCode == "GAME_ENDED");
    check("ván chưa kết thúc thì chưa có bảng kết quả", GameFlow.GetResults(New3()) == null);

    var lf = New3();
    lf.Players[1].PlayerStatus = PlayerStatus.Left;
    lf.CurrentPlayerId = lf.Players[0].MatchPlayerId;
    lf.EndTurn();
    check("người đã rời trận bị bỏ qua lượt", lf.CurrentPlayerId == lf.Players[2].MatchPlayerId);

    foreach (var (n, seed) in new[] { (2, 11), (3, 12), (4, 13) }) PlayBot(map, n, seed, check);
}

void PlayBot(MapData map, int n, int seed, Action<string, bool> check)
{
    var rng = new Random(seed);
    var gs = GameSetup.Create(map, Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList(),
        new[] { "Red", "Blue", "Green", "Yellow" }, rng);
    foreach (var pl in gs.Players)
        TicketRules.KeepTickets(gs, pl.MatchPlayerId, new List<string> { pl.PendingTickets[0].TicketCode });

    List<Guid>? PickCards(Player pl, Route route)
    {
        var loco = pl.HandCards.Where(c => c.IsLocomotive).Select(c => c.CardId).ToList();
        IEnumerable<string> colors = route.IsGrayRoute()
            ? pl.HandCards.Where(c => !c.IsLocomotive).Select(c => c.ColorCode!).Distinct().DefaultIfEmpty("")
            : new[] { route.ColorCode! };
        foreach (var col in colors.OrderByDescending(c => pl.HandCards.Count(h => h.ColorCode == c)))
        {
            var same = pl.HandCards.Where(c => !c.IsLocomotive && c.ColorCode == col).Select(c => c.CardId).ToList();
            if (same.Count + loco.Count < route.RouteLength) continue;
            return same.Take(route.RouteLength).Concat(loco.Take(Math.Max(0, route.RouteLength - same.Count))).ToList();
        }
        return null;
    }

    int turns = 0, passes = 0, claims = 0, bad = 0;
    while (!gs.IsGameEnded() && turns < 3000)
    {
        turns++;
        var cur = gs.GetCurrentPlayer();
        var id = cur.MatchPlayerId;

        bool claimed = false;
        foreach (var route in gs.Routes.Where(x => !x.IsClaimed()).OrderByDescending(x => x.RouteLength))
        {
            if (route.RouteLength > cur.RemainingTrains) continue;
            var ids = PickCards(cur, route);
            if (ids == null) continue;
            var cr = RouteRules.TryClaim(gs, id, route.RouteCode, ids);
            if (cr.Ok) { claims++; claimed = true; break; }
            if (cr.ErrorCode is not ("DOUBLE_ROUTE_BLOCKED" or "DOUBLE_ROUTE_SAME_PLAYER")) bad++;
        }
        if (claimed) continue;

        if (turns % 13 == 0 && TicketRules.DrawTickets(gs, id, rng).Ok)
        {
            TicketRules.KeepTickets(gs, id, new List<string> { cur.PendingTickets[0].TicketCode });
            continue;
        }

        bool turnEnded = false;
        for (int k = 0; k < 2 && !turnEnded; k++)
        {
            var best = cur.HandCards.Where(c => !c.IsLocomotive).GroupBy(c => c.ColorCode)
                .OrderByDescending(grp => grp.Count()).Select(grp => grp.Key).FirstOrDefault();
            int idx = gs.FaceUpCards.FindIndex(c => !c.IsLocomotive && c.ColorCode == best);
            var dr = idx >= 0 ? TrainCardRules.DrawFaceUp(gs, id, idx, rng) : TrainCardRules.DrawFromDeck(gs, id, rng);
            if (!dr.Ok)
            {
                int any = gs.FaceUpCards.FindIndex(c => !c.IsLocomotive);
                if (any >= 0) dr = TrainCardRules.DrawFaceUp(gs, id, any, rng);
                else if (k == 0 && gs.FaceUpCards.Count > 0) dr = TrainCardRules.DrawFaceUp(gs, id, 0, rng);
            }
            if (!dr.Ok) break;
            turnEnded = dr.TurnEnded;
        }
        if (!turnEnded) { if (gs.CardsDrawnThisTurn == 0) passes++; gs.EndTurn(); }
    }

    check($"{n} người: bot chơi hết ván ({turns} lượt, {claims} lần chiếm tuyến, {passes} lần bỏ lượt)", gs.IsGameEnded() && bad == 0);

    var allCards = gs.Players.SelectMany(pl => pl.HandCards).Concat(gs.TrainCardDeck)
        .Concat(gs.TrainCardDiscardPile).Concat(gs.FaceUpCards).ToList();
    check($"{n} người: đủ 110 thẻ tàu, không mất, không trùng",
        allCards.Count == 110 && allCards.Select(c => c.CardId).Distinct().Count() == 110);

    int tickets = gs.Players.Sum(pl => pl.DestinationTickets.Count + pl.PendingTickets.Count)
        + gs.DestinationTicketDeck.Count + gs.DestinationTicketDiscardPile.Count;
    check($"{n} người: đủ {map.DestinationTickets.Count} vé, không mất", tickets == map.DestinationTickets.Count);

    check($"{n} người: toa tàu và điểm tuyến của mỗi người khớp các tuyến đã chiếm", gs.Players.All(pl =>
    {
        var mine = gs.Routes.Where(x => x.OwnerMatchPlayerId == pl.MatchPlayerId).ToList();
        return pl.RemainingTrains >= 0 && pl.RemainingTrains + mine.Sum(x => (int)x.RouteLength) == 45
            && pl.RouteScore == mine.Sum(x => RouteRules.PointsFor(x.RouteLength));
    }));

    var results = GameFlow.GetResults(gs);
    check($"{n} người: bảng kết quả đủ người, xếp đúng thứ tự điểm",
        results != null && results.Count == n && results[0].Place == 1
        && results.Zip(results.Skip(1), (a, b) => a.Total >= b.Total).All(x => x));
    if (results != null)
        Console.WriteLine("    " + string.Join(" | ", results.Select(x =>
            $"hạng {x.Place}: {x.Total} điểm (tuyến {x.RouteScore}, vé +{x.TicketBonus}/-{x.TicketPenalty}, dài nhất {x.LongestRouteLength})")));
}

void Usage()
{
    Console.WriteLine("Cách dùng:");
    Console.WriteLine("  logic     [đường_dẫn_map.json]");
    Console.WriteLine("  auth      <host> <port> <firebaseApiKey> <email> <password> [username]");
    Console.WriteLine("  rooms     [host] [port]  (server phải chạy với --dev)");
    Console.WriteLine("  multiroom [host] [port]  (kiểm thử 2 phòng / 4 client chạy song song, server chạy với --dev)");
    Console.WriteLine("  match     [host] [port]  (1 ván 2 người qua server: kiểm tra lượt, rút bài, bỏ cuộc; server chạy với --dev)");
    Console.WriteLine("  net8      [host] [port]  (kiểm thử mạng Giai đoạn 8 Task 8.2: 17 ca NET-01..NET-14; server chạy với --dev)");
    Console.WriteLine("  sec9      [host] [port]  (kiểm thử bảo mật Giai đoạn 9 Task 9.2: 15 ca SEC9-01..SEC9-15; server chạy với --dev)");
    Console.WriteLine("  map       [đường_dẫn_map.json]");
}