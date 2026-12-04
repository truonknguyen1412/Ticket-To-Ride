using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared.Models;
namespace TicketToRide.Shared.GameLogic;

public static class GameFlow
{
    /// <summary>Bảng kết quả cuối trận; null nếu ván chưa kết thúc.</summary>
    public static List<PlayerResult>? GetResults(GameState gs) =>
        gs.IsGameEnded() ? Scoring.Compute(gs) : null;
}
