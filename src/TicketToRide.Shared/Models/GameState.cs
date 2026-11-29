using TicketToRide.Shared.Enums;

namespace TicketToRide.Shared.Models;

public class GameState
{
    public Guid MatchId { get; set; }
    public List<Player> Players { get; set; } = new();
    public List<Route> Routes { get; set; } = new();
    public List<TrainCard> TrainCardDeck { get; set; } = new();
    public List<TrainCard> FaceUpCards { get; set; } = new();
    public List<TrainCard> TrainCardDiscardPile { get; set; } = new();
    public List<DestinationTicket> DestinationTicketDeck { get; set; } = new();
    public List<DestinationTicket> DestinationTicketDiscardPile { get; set; } = new();
    public Guid CurrentPlayerId { get; set; }
    public int TurnNumber { get; set; }
    public bool IsFinalRound { get; set; }
    public int RemainingFinalTurns { get; set; }
    public long StateVersion { get; set; }
    public int CardsDrawnThisTurn { get; set; }
    public int FinalRoundStartTurn { get; set; }

    public bool IsSetupPhase => Players.Any(p => p.DestinationTickets.Count == 0);

    public Player GetCurrentPlayer() =>
        Players.First(p => p.MatchPlayerId == CurrentPlayerId);

    /// <summary>Chuyển sang người kế tiếp, bỏ qua người đã rời trận.</summary>
    public void MoveToNextPlayer()
    {
        if (Players.Count == 0) return;
        int idx = Players.FindIndex(p => p.MatchPlayerId == CurrentPlayerId);
        for (int off = 1; off <= Players.Count; off++)
        {
            var next = Players[(idx + off) % Players.Count];
            if (next.PlayerStatus != PlayerStatus.Left) { CurrentPlayerId = next.MatchPlayerId; return; }
        }
    }

    /// <summary>Bật vòng cuối: mọi người còn trong trận (kể cả người kích hoạt) chơi thêm một lượt.</summary>
    public void StartFinalRound()
    {
        if (!IsFinalRound)
        {
            IsFinalRound = true;
            RemainingFinalTurns = Players.Count(p => p.PlayerStatus != PlayerStatus.Left);
            FinalRoundStartTurn = TurnNumber;
        }
    }

    public bool IsGameEnded() => IsFinalRound && RemainingFinalTurns <= 0;

    public void IncrementStateVersion() => StateVersion++;

    /// <summary>Kết thúc lượt hiện tại. Lượt kích hoạt vòng cuối không bị trừ; các lượt sau đó mới trừ.</summary>
    public void EndTurn()
    {
        if (IsFinalRound && TurnNumber > FinalRoundStartTurn) RemainingFinalTurns--;
        CardsDrawnThisTurn = 0;
        MoveToNextPlayer();
        TurnNumber++;
        IncrementStateVersion();
    }
}