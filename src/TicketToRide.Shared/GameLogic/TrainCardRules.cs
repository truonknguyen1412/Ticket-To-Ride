using TicketToRide.Shared.Enums;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;
namespace TicketToRide.Shared.GameLogic;

/// <summary>Kết quả của một hành động trong ván (dùng chung cho các luật ở các bước sau).</summary>
public record ActionResult(bool Ok, string ErrorCode = "", string Message = "", bool TurnEnded = false)
{
    public static ActionResult Fail(string code, string msg) => new(false, code, msg);
}

/// <summary>Luật rút thẻ tàu (mục 5): tối đa 2 thẻ/lượt, đầu máy mở, xáo chồng bỏ, thẻ mở có từ 3 đầu máy.</summary>
public static class TrainCardRules
{
    public const int FaceUpSize = 5;

    public static ActionResult DrawFaceUp(GameState gs, Guid playerId, int index, Random rng)
    {
        var err = CheckCanDraw(gs, playerId, out var player);
        if (err != null) return err;
        if (index < 0 || index >= gs.FaceUpCards.Count)
            return ActionResult.Fail(ErrorCodes.InvalidCard, "Thẻ mở không tồn tại");

        var card = gs.FaceUpCards[index];
        if (card.IsLocomotive && gs.CardsDrawnThisTurn > 0)
            return ActionResult.Fail(ErrorCodes.LocomotiveNotAllowed, "Không được lấy đầu máy mở ở lần rút thứ hai");

        player!.AddTrainCard(card);
        gs.CardsDrawnThisTurn++;

        // Thẻ thay thế đặt đúng vị trí vừa lấy; hết thẻ thì bỏ trống vị trí đó
        var replacement = DrawFromPile(gs, rng);
        if (replacement != null) gs.FaceUpCards[index] = replacement;
        else gs.FaceUpCards.RemoveAt(index);

        RefillFaceUp(gs, rng);

        return Finish(gs, tookLocomotiveFirst: card.IsLocomotive && gs.CardsDrawnThisTurn == 1);
    }

    public static ActionResult DrawFromDeck(GameState gs, Guid playerId, Random rng)
    {
        var err = CheckCanDraw(gs, playerId, out var player);
        if (err != null) return err;

        var card = DrawFromPile(gs, rng);
        if (card == null) return ActionResult.Fail(ErrorCodes.NoCards, "Không còn thẻ tàu để rút");

        player!.AddTrainCard(card);
        gs.CardsDrawnThisTurn++;

        // Rút úp trúng đầu máy vẫn chỉ tính là 1 thẻ (được rút tiếp thẻ thứ hai)
        return Finish(gs, tookLocomotiveFirst: false);
    }

    /// <summary>
    /// Lật bù hàng bài mở cho đủ 5 lá (nếu chồng rút/chồng bỏ có bài) rồi kiểm tra luật >= 3 đầu máy.
    /// Gọi sau khi rút bài mở, khi khởi tạo ván, hoặc khi chiếm tuyến trả bài về chồng bỏ.
    /// </summary>
    public static void RefillFaceUp(GameState gs, Random rng)
    {
        while (gs.FaceUpCards.Count < FaceUpSize)
        {
            var c = DrawFromPile(gs, rng);
            if (c == null) break;
            gs.FaceUpCards.Add(c);
        }

        FixTooManyLocomotives(gs, rng);
    }

    /// <summary>
    /// Nếu thẻ mở có từ 3 đầu máy: bỏ toàn bộ hàng bài mở và lật lại tối đa 5 lá mới.
    /// Theo luật FAQ chính thức: tạm dừng quy tắc này nếu toàn bộ bể bài không đủ lá thường để tạo hàng < 3 đầu máy.
    /// </summary>
    public static void FixTooManyLocomotives(GameState gs, Random rng)
    {
        if (gs.FaceUpCards.Count(c => c.IsLocomotive) < 3) return;

        int totalPool = gs.FaceUpCards.Count + gs.TrainCardDeck.Count + gs.TrainCardDiscardPile.Count;
        int totalNonLocos = gs.FaceUpCards.Count(c => !c.IsLocomotive)
                          + gs.TrainCardDeck.Count(c => !c.IsLocomotive)
                          + gs.TrainCardDiscardPile.Count(c => !c.IsLocomotive);
        int targetSize = Math.Min(FaceUpSize, totalPool);

        // Cần ít nhất (targetSize - 2) lá thường để hàng mở có tối đa 2 đầu máy
        if (totalNonLocos < Math.Max(0, targetSize - 2)) return;

        for (int guard = 0; guard < 50 && gs.FaceUpCards.Count(c => c.IsLocomotive) >= 3; guard++)
        {
            gs.TrainCardDiscardPile.AddRange(gs.FaceUpCards);
            gs.FaceUpCards.Clear();
            for (int i = 0; i < FaceUpSize; i++)
            {
                var c = DrawFromPile(gs, rng);
                if (c == null) break;
                gs.FaceUpCards.Add(c);
            }
        }
    }

    // ---- nội bộ ----

    static ActionResult? CheckCanDraw(GameState gs, Guid playerId, out Player? player)
    {
        player = gs.Players.FirstOrDefault(p => p.MatchPlayerId == playerId);
        if (gs.IsGameEnded()) return ActionResult.Fail( ErrorCodes.GameEnded, "Ván chơi đã kết thúc");
        if (player == null) return ActionResult.Fail(ErrorCodes.NotInMatch, "Không phải người chơi trong ván");
        if (player.PlayerStatus == PlayerStatus.Left) return ActionResult.Fail(ErrorCodes.PlayerLeft, "Người chơi đã rời khỏi ván");
        if (gs.IsSetupPhase) return ActionResult.Fail(ErrorCodes.SetupNotDone, "Chờ mọi người chọn vé nhiệm vụ ban đầu");
        if (gs.CurrentPlayerId != playerId) return ActionResult.Fail(ErrorCodes.NotYourTurn, "Chưa tới lượt của bạn");
        if (player.PendingTickets.Count > 0) return ActionResult.Fail(ErrorCodes.TicketsPending, "Cần chọn vé nhiệm vụ trước");
        if (gs.CardsDrawnThisTurn >= 2) return ActionResult.Fail(ErrorCodes.TurnLimitReached, "Bạn đã rút đủ thẻ trong lượt này");
        return null;
    }

    /// <summary>Lấy lá trên cùng chồng rút; hết thì xáo chồng bỏ làm chồng rút mới; hết cả hai thì trả null.</summary>
    static TrainCard? DrawFromPile(GameState gs, Random rng)
    {
        if (gs.TrainCardDeck.Count == 0 && gs.TrainCardDiscardPile.Count > 0)
        {
            gs.TrainCardDeck.AddRange(gs.TrainCardDiscardPile);
            gs.TrainCardDiscardPile.Clear();
            GameSetup.Shuffle(gs.TrainCardDeck, rng);
        }
        return gs.TrainCardDeck.Count == 0 ? null : GameSetup.TakeTop(gs.TrainCardDeck);
    }

    static bool CanDrawMore(GameState gs) =>
        gs.TrainCardDeck.Count > 0 || gs.TrainCardDiscardPile.Count > 0 || gs.FaceUpCards.Any(c => !c.IsLocomotive);

    /// <summary>Hết lượt khi: lấy đầu máy mở ngay lần đầu, đã rút đủ 2 thẻ, hoặc không còn thẻ hợp lệ để rút thêm.</summary>
    static ActionResult Finish(GameState gs, bool tookLocomotiveFirst)
    {
        bool end = tookLocomotiveFirst || gs.CardsDrawnThisTurn >= 2 || !CanDrawMore(gs);
        if (end) gs.EndTurn();
        gs.IncrementStateVersion();
        return new ActionResult(true, TurnEnded: end);
    }
}