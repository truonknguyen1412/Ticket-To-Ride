using TicketToRide.Shared.Enums;
using TicketToRide.Shared.Models;

namespace TicketToRide.Shared.GameLogic;

/// <summary>Luật chiếm tuyến (mục 6) và điểm tuyến (mục 6.1).</summary>
public static class RouteRules
{
    static readonly int[] Points = { 0, 1, 2, 4, 7, 10, 15 };

    public static int PointsFor(int length) => length >= 1 && length <= 6 ? Points[length] : 0;

    public static ActionResult TryClaim(
        GameState gs,
        Guid playerId,
        string routeCode,
        IReadOnlyList<Guid> cardIds,
        Random? rng = null)
    {
        if (gs.IsGameEnded()) return ActionResult.Fail("GAME_ENDED", "Ván chơi đã kết thúc");
        var player = gs.Players.FirstOrDefault(p => p.MatchPlayerId == playerId);
        if (player == null) return ActionResult.Fail("NOT_IN_MATCH", "Không phải người chơi trong ván");
        if (player.PlayerStatus == PlayerStatus.Left) return ActionResult.Fail("PLAYER_LEFT", "Người chơi đã rời khỏi ván");
        if (gs.IsSetupPhase) return ActionResult.Fail("SETUP_NOT_DONE", "Chờ mọi người chọn vé nhiệm vụ ban đầu");
        if (gs.CurrentPlayerId != playerId) return ActionResult.Fail("NOT_YOUR_TURN", "Chưa tới lượt của bạn");
        if (player.PendingTickets.Count > 0) return ActionResult.Fail("TICKETS_PENDING", "Cần chọn vé nhiệm vụ trước");
        if (gs.CardsDrawnThisTurn > 0) return ActionResult.Fail("ACTION_ALREADY_TAKEN", "Bạn đã rút thẻ trong lượt này");

        var route = gs.Routes.FirstOrDefault(r => r.RouteCode == routeCode);
        if (route == null) return ActionResult.Fail("ROUTE_NOT_FOUND", "Tuyến không tồn tại");
        if (route.IsClaimed()) return ActionResult.Fail("ROUTE_CLAIMED", "Tuyến đã có người chiếm");

        // Tuyến đôi: 2-3 người chỉ 1 nhánh; 4 người được cả 2 nhánh nhưng không cùng một người
        foreach (var s in gs.Routes.Where(r => r != route && r.IsClaimed() && IsSameCityPair(r, route)))
        {
            if (gs.Players.Count < 4)
                return ActionResult.Fail("DOUBLE_ROUTE_BLOCKED", "Trận dưới 4 người chỉ được chiếm một nhánh của tuyến đôi");
            if (s.OwnerMatchPlayerId == playerId)
                return ActionResult.Fail("DOUBLE_ROUTE_SAME_PLAYER", "Không được chiếm cả hai nhánh của tuyến đôi");
        }

        if (player.RemainingTrains < route.RouteLength)
            return ActionResult.Fail("NOT_ENOUGH_TRAINS", "Không đủ toa tàu");
        if (cardIds.Count != route.RouteLength || cardIds.Distinct().Count() != cardIds.Count)
            return ActionResult.Fail("INVALID_CARD_COUNT", "Số thẻ phải bằng độ dài tuyến");

        var found = cardIds.Select(id => player.HandCards.FirstOrDefault(c => c.CardId == id)).ToList();
        if (found.Any(c => c == null)) return ActionResult.Fail("CARDS_NOT_IN_HAND", "Có thẻ không nằm trong tay bạn");
        var chosen = found.Select(c => c!).ToList();

        var colors = chosen
            .Where(c => !c.IsLocomotive)
            .Select(c => c.ColorCode ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (route.IsGrayRoute())
        {
            if (colors.Count > 1) return ActionResult.Fail("MIXED_COLORS", "Tuyến xám chỉ dùng một màu (và đầu máy)");
        }
        else if (colors.Any(c => !string.Equals(c, route.ColorCode, StringComparison.OrdinalIgnoreCase)))
        {
            return ActionResult.Fail("WRONG_COLOR", "Thẻ không đúng màu tuyến");
        }

        // Hợp lệ: thực hiện
        player.RemoveTrainCards(chosen);
        gs.TrainCardDiscardPile.AddRange(chosen);
        TrainCardRules.RefillFaceUp(gs, rng ?? Random.Shared);

        route.SetOwner(playerId);
        player.UpdateRemainingTrains(player.RemainingTrains - route.RouteLength);
        player.UpdateRouteScore(PointsFor(route.RouteLength));
        if (player.RemainingTrains <= 2) gs.StartFinalRound();
        gs.EndTurn();
        gs.IncrementStateVersion();
        return new ActionResult(true, TurnEnded: true);
    }

    static bool IsSameCityPair(Route a, Route b) =>
        (a.CityACode == b.CityACode && a.CityBCode == b.CityBCode) ||
        (a.CityACode == b.CityBCode && a.CityBCode == b.CityACode);
}