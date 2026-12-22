using TicketToRide.Shared.Enums;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;
namespace TicketToRide.Shared.GameLogic;

public record PlayerResult(Guid MatchPlayerId, int RouteScore, int TicketBonus, int TicketPenalty,
    int LongestRouteLength, int LongestRouteBonus, int CompletedTickets, int FailedTickets, int Total, int Place);

/// <summary>Rút và chọn vé nhiệm vụ (mục 3 và 7).</summary>
public static class TicketRules
{
    public static ActionResult DrawTickets(GameState gs, Guid playerId, Random rng)
    {
        if (gs.IsGameEnded()) return ActionResult.Fail( ErrorCodes.GameEnded, "Ván chơi đã kết thúc");
        var player = gs.Players.FirstOrDefault(p => p.MatchPlayerId == playerId);
        if (player == null) return ActionResult.Fail(ErrorCodes.NotInMatch, "Không phải người chơi trong ván");
        if (player.PlayerStatus == PlayerStatus.Left) return ActionResult.Fail(ErrorCodes.PlayerLeft, "Người chơi đã rời khỏi ván");
        if (gs.IsSetupPhase) return ActionResult.Fail(ErrorCodes.SetupNotDone, "Chờ mọi người chọn vé nhiệm vụ ban đầu");
        if (gs.CurrentPlayerId != playerId) return ActionResult.Fail(ErrorCodes.NotYourTurn, "Chưa tới lượt của bạn");
        if (player.PendingTickets.Count > 0) return ActionResult.Fail(ErrorCodes.TicketsPending, "Cần chọn vé nhiệm vụ trước");
        if (gs.CardsDrawnThisTurn > 0) return ActionResult.Fail(ErrorCodes.ActionAlreadyTaken, "Bạn đã rút thẻ trong lượt này");

        if (gs.DestinationTicketDeck.Count <= 3 && gs.DestinationTicketDiscardPile.Count > 0)
        {
            gs.DestinationTicketDeck.AddRange(gs.DestinationTicketDiscardPile);
            gs.DestinationTicketDiscardPile.Clear();
            GameSetup.Shuffle(gs.DestinationTicketDeck, rng);
        }
        if (gs.DestinationTicketDeck.Count == 0) return ActionResult.Fail(ErrorCodes.NoTickets, "Không còn vé nhiệm vụ để rút");

        int n = Math.Min(3, gs.DestinationTicketDeck.Count);
        for (int i = 0; i < n; i++) player.PendingTickets.Add(GameSetup.TakeTop(gs.DestinationTicketDeck));
        gs.IncrementStateVersion();
        return new ActionResult(true);
    }

    /// <summary>Chọn vé giữ lại trong số vé đang chờ. Chọn lần đầu (đầu ván) không tốn lượt; chọn khi rút vé giữa ván thì hết lượt.</summary>
    public static ActionResult KeepTickets(GameState gs, Guid playerId, IReadOnlyList<string> keepCodes)
    {
        if (gs.IsGameEnded()) return ActionResult.Fail( ErrorCodes.GameEnded, "Ván chơi đã kết thúc");
        var player = gs.Players.FirstOrDefault(p => p.MatchPlayerId == playerId);
        if (player == null) return ActionResult.Fail(ErrorCodes.NotInMatch, "Không phải người chơi trong ván");
        if (player.PlayerStatus == PlayerStatus.Left) return ActionResult.Fail(ErrorCodes.PlayerLeft, "Người chơi đã rời khỏi ván");
        if (player.PendingTickets.Count == 0) return ActionResult.Fail(ErrorCodes.NoPendingTickets, "Không có vé nào đang chờ chọn");

        bool initial = gs.IsSetupPhase;
        if (!initial && gs.CurrentPlayerId != playerId) return ActionResult.Fail(ErrorCodes.NotYourTurn, "Chưa tới lượt của bạn");

        var keepSet = keepCodes.ToHashSet();
        var keep = player.PendingTickets.Where(t => keepSet.Contains(t.TicketCode)).ToList();
        if (keepSet.Count != keepCodes.Count || keep.Count != keepCodes.Count)
            return ActionResult.Fail(ErrorCodes.InvalidTicket, "Vé chọn không nằm trong số vé đang chờ");
        if (keep.Count < 1) return ActionResult.Fail(ErrorCodes.MustKeepOne, "Phải giữ lại ít nhất 1 vé");

        foreach (var t in player.PendingTickets)
        {
            if (keepSet.Contains(t.TicketCode)) player.AddDestinationTicket(t);
            else gs.DestinationTicketDiscardPile.Add(t);
        }
        player.PendingTickets.Clear();

        if (gs.IsSetupPhase && gs.Players
             .Where(p => p.PlayerStatus != PlayerStatus.Left)
             .All(p => p.PendingTickets.Count == 0))
            gs.IsSetupPhase = false;

        if (!initial) gs.EndTurn();
        gs.IncrementStateVersion();
        return new ActionResult(true, TurnEnded: !initial);
    }
}

/// <summary>Vé hoàn thành, tuyến liên tục dài nhất và điểm cuối trận (mục 8 và 9).</summary>
public static class Scoring
{
    public static bool IsConnected(GameState gs, Player p, string from, string to)
    {
        if (from == to) return true;
        var adj = new Dictionary<string, List<string>>();
        foreach (var r in gs.Routes.Where(r => r.OwnerMatchPlayerId == p.MatchPlayerId))
        {
            if (!adj.TryGetValue(r.CityACode, out var la)) adj[r.CityACode] = la = new();
            la.Add(r.CityBCode);
            if (!adj.TryGetValue(r.CityBCode, out var lb)) adj[r.CityBCode] = lb = new();
            lb.Add(r.CityACode);
        }
        var seen = new HashSet<string> { from };
        var q = new Queue<string>();
        q.Enqueue(from);
        while (q.Count > 0)
        {
            var c = q.Dequeue();
            if (!adj.TryGetValue(c, out var ns)) continue;
            foreach (var n in ns)
                if (seen.Add(n)) { if (n == to) return true; q.Enqueue(n); }
        }
        return false;
    }

    /// <summary>Đường đi dài nhất (tổng toa) không dùng lại tuyến nào; được đi qua lại cùng một thành phố.</summary>
    public static int LongestTrail(GameState gs, Guid playerId)
    {
        var edges = gs.Routes.Where(r => r.OwnerMatchPlayerId == playerId).ToList();
        if (edges.Count == 0) return 0;

        var adj = new Dictionary<string, List<(string Next, int EdgeIdx, int Length)>>();
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            if (!adj.TryGetValue(e.CityACode, out var la)) adj[e.CityACode] = la = new();
            la.Add((e.CityBCode, i, e.RouteLength));
            if (!adj.TryGetValue(e.CityBCode, out var lb)) adj[e.CityBCode] = lb = new();
            lb.Add((e.CityACode, i, e.RouteLength));
        }

        var used = new bool[edges.Count];
        int best = 0;

        void Dfs(string city, int len)
        {
            if (len > best) best = len;
            if (!adj.TryGetValue(city, out var nexts)) return;
            foreach (var (next, idx, edgeLen) in nexts)
            {
                if (used[idx]) continue;
                used[idx] = true;
                Dfs(next, len + edgeLen);
                used[idx] = false;
            }
        }

        foreach (var city in adj.Keys) Dfs(city, 0);
        return best;
    }

    public static List<PlayerResult> Compute(GameState gs)
    {
        var longest = gs.Players.ToDictionary(p => p.MatchPlayerId, p => LongestTrail(gs, p.MatchPlayerId));
        int maxLen = longest.Count == 0 ? 0 : longest.Values.Max();
        var rows = new List<PlayerResult>();
        foreach (var p in gs.Players)
        {
            int bonus = 0, penalty = 0, completed = 0, failed = 0;
            foreach (var t in p.DestinationTickets)
            {
                if (IsConnected(gs, p, t.CityACode, t.CityBCode))
                {
                    bonus += t.Points;
                    completed++;
                }
                else
                {
                    penalty += t.Points;
                    failed++;
                }
            }

            int lb = maxLen > 0 && longest[p.MatchPlayerId] == maxLen ? 10 : 0;
            rows.Add(new PlayerResult(
                p.MatchPlayerId,
                p.RouteScore,
                bonus,
                penalty,
                longest[p.MatchPlayerId],
                lb,
                completed,
                failed,
                p.RouteScore + bonus - penalty + lb,
                0));
        }

        // Luật phân hạng chuẩn Ticket to Ride: Tổng điểm -> Số vé hoàn thành -> Thưởng tuyến dài nhất
        rows = rows
            .OrderByDescending(r => r.Total)
            .ThenByDescending(r => r.CompletedTickets)
            .ThenByDescending(r => r.LongestRouteLength)
            .ToList();

        for (int i = 0; i < rows.Count; i++)
        {
            int place = i + 1;
            if (i > 0
                && rows[i].Total == rows[i - 1].Total
                && rows[i].CompletedTickets == rows[i - 1].CompletedTickets
                && rows[i].LongestRouteLength == rows[i - 1].LongestRouteLength)
            {
                place = rows[i - 1].Place;
            }
            rows[i] = rows[i] with { Place = place };
        }
        return rows;
    }
}