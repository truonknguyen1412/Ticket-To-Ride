using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared.Models;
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
            return ActionResult.Fail("INVALID_CARD", "Thẻ mở không tồn tại");

        var card = gs.FaceUpCards[index];
        if (card.IsLocomotive && gs.CardsDrawnThisTurn > 0)
            return ActionResult.Fail("LOCOMOTIVE_NOT_ALLOWED", "Không được lấy đầu máy mở ở lần rút thứ hai");

        player!.AddTrainCard(card);
        gs.CardsDrawnThisTurn++;

        // Thẻ thay thế đặt đúng vị trí vừa lấy; hết thẻ thì bỏ trống vị trí đó
        var replacement = DrawFromPile(gs, rng);
        if (replacement != null) gs.FaceUpCards[index] = replacement;
        else gs.FaceUpCards.RemoveAt(index);
        FixTooManyLocomotives(gs, rng);

        return Finish(gs, tookLocomotiveFirst: card.IsLocomotive && gs.CardsDrawnThisTurn == 1);
    }

    public static ActionResult DrawFromDeck(GameState gs, Guid playerId, Random rng)
    {
        var err = CheckCanDraw(gs, playerId, out var player);
        if (err != null) return err;

        var card = DrawFromPile(gs, rng);
        if (card == null) return ActionResult.Fail("NO_CARDS", "Không còn thẻ tàu để rút");

        player!.AddTrainCard(card);
        gs.CardsDrawnThisTurn++;
        return Finish(gs, tookLocomotiveFirst: false);
    }

    /// <summary>Nếu thẻ mở có từ 3 đầu máy: bỏ cả 5 lá và lật 5 lá mới.</summary>
    public static void FixTooManyLocomotives(GameState gs, Random rng)
    {
        for (int guard = 0; guard < 10 && gs.FaceUpCards.Count(c => c.IsLocomotive) >= 3; guard++)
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
        if (gs.IsGameEnded()) return ActionResult.Fail("GAME_ENDED", "Ván chơi đã kết thúc");
        if (player == null) return ActionResult.Fail("NOT_IN_MATCH", "Không phải người chơi trong ván");
        if (gs.IsSetupPhase) return ActionResult.Fail("SETUP_NOT_DONE", "Chờ mọi người chọn vé nhiệm vụ ban đầu");
        if (gs.CurrentPlayerId != playerId) return ActionResult.Fail("NOT_YOUR_TURN", "Chưa tới lượt của bạn");
        if (player.PendingTickets.Count > 0) return ActionResult.Fail("TICKETS_PENDING", "Cần chọn vé nhiệm vụ trước");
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
        return new ActionResult(true, TurnEnded: end);
    }
}