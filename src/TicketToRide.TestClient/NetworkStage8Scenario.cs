using System.Text.Json;
using TicketToRide.ClientCore;
using TicketToRide.Shared.Net;

namespace TicketToRide.TestClient;

public static class NetworkStage8Scenario
{
    public static async Task<int> RunAsync(string[] args)
    {
        var host = args.Length > 1 ? args[1] : "127.0.0.1";
        var port = 5000;
        if (args.Length > 2 && (!int.TryParse(args[2], out port) || port is <= 0 or > 65535))
        {
            Console.WriteLine("Cổng không hợp lệ. Dùng: dotnet run --project src/TicketToRide.TestClient -- net8 [host] [port]");
            return 1;
        }

        int failed = 0;
        var results = new List<(string Id, string Name, bool Passed, string Detail)>();

        void Record(string id, string name, bool ok, string detail)
        {
            results.Add((id, name, ok, detail));
            Console.WriteLine(ok
                ? $"  [PASS] {id} - {name}: {detail}"
                : $"  [FAIL] {id} - {name}: {detail}");
            if (!ok) failed++;
        }

        async Task ExpectErrorAsync(string id, string name, string expectedCode, Func<Task> action)
        {
            try
            {
                await action();
                Record(id, name, false, $"Lẽ ra phải nhận {expectedCode} nhưng lại thành công");
            }
            catch (ServerErrorException ex) when (ex.Code == expectedCode)
            {
                Record(id, name, true, $"Server từ chối đúng mã {ex.Code} ({ex.Message})");
            }
            catch (Exception ex)
            {
                Record(id, name, false, $"Nhận {ex.GetType().Name} ({ex.Message}), mong đợi {expectedCode}");
            }
        }

        Console.WriteLine("\n=== GIAI ĐOẠN 8 (TASK 8.2) — KIỂM THỬ MẠNG NHIỀU CLIENT ===");
        Console.WriteLine($"Đích: {host}:{port} (yêu cầu Server bật --dev)\n");

        // =====================================================================
        // NHÓM 1: MÃ PHÒNG SAI, PHÒNG ĐẦY, TRÙNG TÊN, QUYỀN PHÒNG CHỜ, TRANH SLOT
        // =====================================================================
        var c1 = new GameClient();
        var c2 = new GameClient();
        var c3 = new GameClient();
        var c4 = new GameClient();
        var c5 = new GameClient();
        var c6 = new GameClient();
        try
        {
            await c1.ConnectAsync(host, port, "Net8_Host");
            await c2.ConnectAsync(host, port, "Net8_P2");
            await c3.ConnectAsync(host, port, "Net8_P3");
            await c4.ConnectAsync(host, port, "Net8_P4");
            await c5.ConnectAsync(host, port, "Net8_P5");
            await c6.ConnectAsync(host, port, "Net8_Host"); // cố ý trùng tên với c1

            // NET-01 & NET-02: Mã phòng sai & mã rỗng
            await ExpectErrorAsync("NET-01", "Mã phòng không tồn tại", ErrorCodes.RoomNotFound,
                () => c2.JoinRoomAsync("999999"));
            await ExpectErrorAsync("NET-02", "Mã phòng rỗng/khoảng trắng", ErrorCodes.BadPayload,
                () => c2.JoinRoomAsync("   "));

            var roomCode = await c1.CreateRoomAsync();
            await c2.JoinRoomAsync(roomCode);

            // NET-04 (a, b): Trùng tên & vào lại khi đã ở trong phòng
            await ExpectErrorAsync("NET-04a", "Trùng tên trong phòng", ErrorCodes.NameTaken,
                () => c6.JoinRoomAsync(roomCode));
            await ExpectErrorAsync("NET-04b", "Vào phòng khi đang ở trong phòng", ErrorCodes.AlreadyInRoom,
                () => c2.JoinRoomAsync(roomCode));

            // NET-05 (a, b): Quyền chủ phòng & chưa sẵn sàng
            await ExpectErrorAsync("NET-05a", "Khách không phải chủ phòng bấm bắt đầu", ErrorCodes.NotHost,
                () => c2.StartGameAsync());
            await ExpectErrorAsync("NET-05b", "Chủ phòng bắt đầu khi khách chưa sẵn sàng", ErrorCodes.NotAllReady,
                () => c1.StartGameAsync());

            // Thêm người thứ 3 để chuẩn bị tranh slot thứ 4
            await c3.JoinRoomAsync(roomCode);

            // NET-08: 2 client (c4 & c5) cùng bắn JOIN_ROOM tranh slot thứ 4 đồng thời
            var joinTasks = new[]
            {
                TryJoinAsync(c4, roomCode),
                TryJoinAsync(c5, roomCode)
            };
            var joinOutcomes = await Task.WhenAll(joinTasks);
            int joinedOk = joinOutcomes.Count(x => x.Ok);
            int roomFullErrors = joinOutcomes.Count(x => !x.Ok && x.ErrorCode == ErrorCodes.RoomFull);
            await WaitUntilAsync(() => c1.CurrentRoom?.Players.Count == Protocol.MaxPlayers, 2000);
            int memberCount = c1.CurrentRoom?.Players.Count ?? -1;

            Record("NET-08", "2 client tranh slot thứ 4 đồng thời",
                joinedOk == 1 && roomFullErrors == 1 && memberCount == Protocol.MaxPlayers,
                $"Thành công={joinedOk}, ROOM_FULL={roomFullErrors}, sĩ số phòng={memberCount}");

            // NET-03: Phòng đã đủ 4/4, client thứ 6 (đổi tên khác) cố vào tiếp
            var loser = joinOutcomes[0].Ok ? c5 : c4;
            await ExpectErrorAsync("NET-03", "Vào phòng đã đầy (4/4)", ErrorCodes.RoomFull,
                () => loser.JoinRoomAsync(roomCode));

            // NET-11: Rời phòng ở Lobby (khách rời -> chủ phòng rời -> chuyển Host)
            var roomUpdatedCount = 0;
            string? latestHostId = null;
            int latestPlayersCount = -1;
            c2.RoomUpdated += r =>
            {
                roomUpdatedCount++;
                latestHostId = r.HostId;
                latestPlayersCount = r.Players.Count;
            };

            await c3.LeaveRoomAsync();
            await WaitUntilAsync(() => latestPlayersCount == 3, 2000);
            bool guestLeftOk = latestPlayersCount == 3;

            var oldHostId = c1.PlayerId;
            await c1.LeaveRoomAsync();
            await WaitUntilAsync(() => latestPlayersCount == 2 && !string.Equals(latestHostId, oldHostId, StringComparison.OrdinalIgnoreCase), 2500);
            bool hostTransferOk = latestPlayersCount == 2
                && !string.IsNullOrEmpty(latestHostId)
                && !string.Equals(latestHostId, oldHostId, StringComparison.OrdinalIgnoreCase);

            Record("NET-11", "Rời phòng ở Lobby & chuyển quyền chủ phòng",
                guestLeftOk && hostTransferOk,
                $"Sau khách rời={guestLeftOk}, sau chủ rời sĩ số={latestPlayersCount}, host mới khác host cũ={hostTransferOk}");
        }
        finally
        {
            await SafeCleanupAsync(true, c1, c2, c3, c4, c5, c6);
        }

        // =====================================================================
        // NHÓM 2: SAI LƯỢT, 2 ACTION GẦN ĐỒNG THỜI TRONG TRẬN, RỜI PHÒNG GIỮA TRẬN
        // =====================================================================
        var g1 = new GameClient();
        var g2 = new GameClient();
        var g3 = new GameClient();
        var intruder = new GameClient();
        var snapLock = new object();
        JsonElement? snap1 = null, snap2 = null, snap3 = null;
        JsonElement? ended1 = null, ended2 = null, ended3 = null;
        bool gotEnd1 = false, gotEnd2 = false, gotEnd3 = false;

        g1.GameSnapshotUpdated += s => { lock (snapLock) snap1 = s.Clone(); };
        g2.GameSnapshotUpdated += s => { lock (snapLock) snap2 = s.Clone(); };
        g3.GameSnapshotUpdated += s => { lock (snapLock) snap3 = s.Clone(); };
        g1.GameEnded += e => { lock (snapLock) { ended1 = e?.Clone(); gotEnd1 = true; } };
        g2.GameEnded += e => { lock (snapLock) { ended2 = e?.Clone(); gotEnd2 = true; } };
        g3.GameEnded += e => { lock (snapLock) { ended3 = e?.Clone(); gotEnd3 = true; } };

        JsonElement? ReadSnap(Func<JsonElement?> getter) { lock (snapLock) return getter(); }

        try
        {
            await g1.ConnectAsync(host, port, "Match8_P1");
            await g2.ConnectAsync(host, port, "Match8_P2");
            await g3.ConnectAsync(host, port, "Match8_P3");
            await intruder.ConnectAsync(host, port, "Match8_Intruder");

            var code = await g1.CreateRoomAsync();
            await g2.JoinRoomAsync(code);
            await g3.JoinRoomAsync(code);
            await g2.SetReadyAsync(true);
            await g3.SetReadyAsync(true);
            await g1.StartGameAsync();

            bool started = await WaitUntilAsync(() =>
                ReadSnap(() => snap1).HasValue &&
                ReadSnap(() => snap2).HasValue &&
                ReadSnap(() => snap3).HasValue, 4000);

            if (!started)
            {
                Record("SETUP-2", "Khởi tạo trận 3 người", false, "Không nhận đủ GameSnapshot khởi tạo");
                return failed;
            }

            // NET-04c: Vào phòng đang IN_GAME
            await ExpectErrorAsync("NET-04c", "Vào phòng đang chơi (IN_GAME)", ErrorCodes.RoomInGame,
                () => intruder.JoinRoomAsync(code));

            // Cả 3 người chọn 1 vé ban đầu để kết thúc setup phase
            var t1 = FirstPendingTicket(ReadSnap(() => snap1)!.Value, g1.PlayerId);
            var t2 = FirstPendingTicket(ReadSnap(() => snap2)!.Value, g2.PlayerId);
            var t3 = FirstPendingTicket(ReadSnap(() => snap3)!.Value, g3.PlayerId);
            await Task.WhenAll(g1.KeepTicketsAsync(t1), g2.KeepTicketsAsync(t2), g3.KeepTicketsAsync(t3));

            bool setupDone = await WaitUntilAsync(() =>
                !IsSetupPhase(ReadSnap(() => snap1)) &&
                !string.IsNullOrEmpty(ReadTurnPlayerId(ReadSnap(() => snap1))), 4000);

            if (!setupDone)
            {
                Record("SETUP-3", "Hoàn tất chọn vé ban đầu", false, "Không thoát khỏi SetupPhase");
                return failed;
            }

            var allPlayers = new[] { g1, g2, g3 };
            GameClient CurrentActor()
            {
                var turnId = ReadTurnPlayerId(ReadSnap(() => snap1));
                return allPlayers.First(p => string.Equals(p.PlayerId, turnId, StringComparison.OrdinalIgnoreCase));
            }

            // NET-06: Hành động sai lượt
            var actor = CurrentActor();
            var wrongPlayer = allPlayers.First(p => !ReferenceEquals(p, actor));
            await ExpectErrorAsync("NET-06", "Hành động sai lượt (rút bài)", ErrorCodes.NotYourTurn,
                () => wrongPlayer.DrawDeckCardAsync());

            // NET-10: 2 client (1 đúng lượt, 1 sai lượt) bắn DRAW_CARD gần đồng thời
            var concurrentTwo = await Task.WhenAll(
                TryDrawDeckAsync(actor),
                TryDrawDeckAsync(wrongPlayer));
            bool net10Ok = concurrentTwo[0].Ok && !concurrentTwo[1].Ok && concurrentTwo[1].ErrorCode == ErrorCodes.NotYourTurn;
            Record("NET-10", "2 client bắn action đồng thời (1 đúng, 1 sai lượt)",
                net10Ok,
                $"Đúng lượt ok={concurrentTwo[0].Ok}, Sai lượt={concurrentTwo[1].ErrorCode ?? "OK"}");

            // Kết thúc nốt lá thứ 2 của lượt này để kiểm tra NET-07 (rút quá 2 lá -> hết lượt)
            await actor.DrawDeckCardAsync();
            await WaitUntilAsync(() => !string.Equals(ReadTurnPlayerId(ReadSnap(() => snap1)), actor.PlayerId, StringComparison.OrdinalIgnoreCase), 3000);

            await ExpectErrorAsync("NET-07", "Rút tiếp lá thứ 3 sau khi đã hết lượt", ErrorCodes.NotYourTurn,
                () => actor.DrawDeckCardAsync());

            // NET-09: 1 client spam 3 lệnh rút bài gần đồng thời trong cùng 1 lượt mới
            var spamActor = CurrentActor();
            var spamResults = await Task.WhenAll(
                TryDrawDeckAsync(spamActor),
                TryDrawDeckAsync(spamActor),
                TryDrawDeckAsync(spamActor));
            int spamOk = spamResults.Count(x => x.Ok);
            int spamRejected = spamResults.Count(x => !x.Ok && x.ErrorCode == ErrorCodes.NotYourTurn);

            await WaitUntilAsync(() =>
                g1.CurrentStateVersion == g2.CurrentStateVersion &&
                g2.CurrentStateVersion == g3.CurrentStateVersion, 3000);
            bool versionsSynced = g1.CurrentStateVersion == g2.CurrentStateVersion && g2.CurrentStateVersion == g3.CurrentStateVersion;

            Record("NET-09", "1 client spam 3 lệnh rút bài gần đồng thời",
                spamOk == 2 && spamRejected == 1 && versionsSynced,
                $"Thành công={spamOk}, NOT_YOUR_TURN={spamRejected}, StateVer=({g1.CurrentStateVersion},{g2.CurrentStateVersion},{g3.CurrentStateVersion})");

            // NET-12: Người đang có lượt rời trận (3 -> 2 người), ván phải tiếp tục & chuyển lượt an toàn
            var leavingActor = CurrentActor();
            var remaining = allPlayers.Where(p => !ReferenceEquals(p, leavingActor)).ToArray();
            var probe = remaining[0];

            await leavingActor.LeaveRoomAsync();
            bool turnShifted = await WaitUntilAsync(() =>
            {
                var s = ReadSnap(() => ReferenceEquals(probe, g1) ? snap1 : ReferenceEquals(probe, g2) ? snap2 : snap3);
                var cur = ReadTurnPlayerId(s);
                return !string.IsNullOrEmpty(cur) && !string.Equals(cur, leavingActor.PlayerId, StringComparison.OrdinalIgnoreCase);
            }, 3500);

            var nextSnap = ReadSnap(() => ReferenceEquals(probe, g1) ? snap1 : ReferenceEquals(probe, g2) ? snap2 : snap3);
            var nextTurnId = ReadTurnPlayerId(nextSnap);
            var nextActor = remaining.FirstOrDefault(p => string.Equals(p.PlayerId, nextTurnId, StringComparison.OrdinalIgnoreCase));
            bool nextCanPlay = false;
            if (nextActor != null)
            {
                var drawAfterLeave = await TryDrawDeckAsync(nextActor);
                nextCanPlay = drawAfterLeave.Ok;
            }
            Record("NET-12", "Người đang tới lượt rời trận (3 -> 2 người)",
                turnShifted && nextCanPlay,
                $"Chuyển lượt={turnShifted}, người kế tiếp rút bài ok={nextCanPlay}");

            // NET-13: Thêm 1 người rời -> chỉ còn 1 người -> nhận GAME_ENDED kèm bảng kết quả
            var secondLeaver = remaining[0];
            var lastSurvivor = remaining[1];
            await secondLeaver.LeaveRoomAsync();

            bool survivorGotEnd = await WaitUntilAsync(() =>
            {
                lock (snapLock)
                {
                    if (ReferenceEquals(lastSurvivor, g1)) return gotEnd1;
                    if (ReferenceEquals(lastSurvivor, g2)) return gotEnd2;
                    return gotEnd3;
                }
            }, 4000);

            JsonElement? endPayload;
            lock (snapLock)
            {
                endPayload = ReferenceEquals(lastSurvivor, g1) ? ended1
                    : ReferenceEquals(lastSurvivor, g2) ? ended2 : ended3;
            }

            bool hasResultsArray = survivorGotEnd
                && endPayload.HasValue
                && endPayload.Value.TryGetProperty("results", out var rs)
                && rs.ValueKind == JsonValueKind.Array
                && rs.GetArrayLength() >= 2;

            Record("NET-13", "Đối thủ cuối rời trận -> thắng bỏ cuộc (GAME_ENDED)",
                hasResultsArray,
                $"Nhận GAME_ENDED={survivorGotEnd}, có bảng results={hasResultsArray}");
        }
        finally
        {
            await SafeCleanupAsync(true, g1, g2, g3, intruder);
        }

        // =====================================================================
        // NHÓM 3: NGẮT KẾT NỐI TCP ĐỘT NGỘT & SỨC KHỎE SERVER
        // =====================================================================
        var d1 = new GameClient();
        var d2 = new GameClient();
        var health = new GameClient();
        try
        {
            await d1.ConnectAsync(host, port, "Drop_Host");
            await d2.ConnectAsync(host, port, "Drop_Guest");
            var dropCode = await d1.CreateRoomAsync();
            await d2.JoinRoomAsync(dropCode);

            // Đóng cứng TCP của d2 không gọi LeaveRoomAsync
            d2.Dispose();
            await Task.Delay(400);

            // Kiểm tra Server vẫn sống, không treo, phục vụ client mới bình thường
            await health.ConnectAsync(host, port, "Health_Check");
            var healthRoom = await health.CreateRoomAsync();
            Record("NET-14", "Ngắt kết nối đột ngột không làm treo Server",
                !string.IsNullOrEmpty(healthRoom),
                $"Client mới vẫn tạo phòng {healthRoom} bình thường sau TCP drop");
        }
        catch (Exception ex)
        {
            Record("NET-14", "Ngắt kết nối đột ngột không làm treo Server", false, ex.Message);
        }
        finally
        {
            await SafeCleanupAsync(true, d1, health);
            d2.Dispose();
        }

        // =====================================================================
        // TỔNG KẾT BẢNG KẾT QUẢ PASS / FAIL
        // =====================================================================
        Console.WriteLine("\n================ TỔNG HỢP KẾT QUẢ TASK 8.2 ================");
        foreach (var r in results)
            Console.WriteLine($"  [{(r.Passed ? "PASS" : "FAIL")}] {r.Id,-8} | {r.Name}");
        Console.WriteLine($"Tổng số ca: {results.Count} | Đạt: {results.Count - failed} | Lỗi: {failed}");
        Console.WriteLine("===========================================================\n");

        return failed;
    }

    static async Task<(bool Ok, string? ErrorCode)> TryJoinAsync(GameClient client, string roomCode)
    {
        try
        {
            await client.JoinRoomAsync(roomCode);
            return (true, null);
        }
        catch (ServerErrorException ex)
        {
            return (false, ex.Code);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name);
        }
    }

    static async Task<(bool Ok, string? ErrorCode)> TryDrawDeckAsync(GameClient client)
    {
        try
        {
            await client.DrawDeckCardAsync();
            return (true, null);
        }
        catch (ServerErrorException ex)
        {
            return (false, ex.Code);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name);
        }
    }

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

    static List<string> FirstPendingTicket(JsonElement snap, string? myId)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(myId) || !snap.TryGetProperty("players", out var players) || players.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var pl in players.EnumerateArray())
        {
            if (pl.TryGetProperty("playerId", out var pid)
                && string.Equals(pid.GetString(), myId, StringComparison.OrdinalIgnoreCase)
                && pl.TryGetProperty("pendingTickets", out var arr)
                && arr.ValueKind == JsonValueKind.Array
                && arr.GetArrayLength() > 0
                && arr[0].TryGetProperty("ticketCode", out var codeEl)
                && codeEl.GetString() is string tc)
            {
                list.Add(tc);
                break;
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

    static bool IsSetupPhase(JsonElement? snap)
    {
        if (snap.HasValue && snap.Value.TryGetProperty("isSetupPhase", out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return el.GetBoolean();
        return false;
    }
}