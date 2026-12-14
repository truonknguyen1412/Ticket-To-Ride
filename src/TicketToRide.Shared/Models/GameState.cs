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
    public int CardsDrawnThisTurn { get; set; }
    public bool IsSetupPhase { get; set; } = true;
    public bool IsFinalRound { get; set; }
    public int RemainingFinalTurns { get; set; }
    public long StateVersion { get; set; }

    public Player GetCurrentPlayer() =>
        Players.First(p => p.MatchPlayerId == CurrentPlayerId);

    public void MoveToNextPlayer()
    {
        if (Players.Count == 0) return;

        int currentIndex = Players.FindIndex(p => p.MatchPlayerId == CurrentPlayerId);
        int startIndex = currentIndex >= 0 ? currentIndex : 0;

        for (int step = 1; step <= Players.Count; step++)
        {
            int nextIndex = (startIndex + step) % Players.Count;
            var candidate = Players[nextIndex];
            if (candidate.PlayerStatus != PlayerStatus.Left)
            {
                CurrentPlayerId = candidate.MatchPlayerId;
                if (nextIndex <= startIndex && TurnNumber > 0)
                    TurnNumber++;
                break;
            }
        }

        CardsDrawnThisTurn = 0;
        if (IsFinalRound && RemainingFinalTurns > 0)
            RemainingFinalTurns--;
    }

    public void EndTurn() => MoveToNextPlayer();

    public void StartFinalRound()
    {
        if (!IsFinalRound)
        {
            IsFinalRound = true;
            int activeCount = Players.Count(p => p.PlayerStatus != PlayerStatus.Left);
            RemainingFinalTurns = Math.Max(1, activeCount) + 1;
        }
    }

    /// <summary>
    /// Đánh dấu người chơi rời trận, trả vé đang chờ chọn về chồng bỏ,
    /// đồng bộ vòng cuối và chuyển lượt nếu đang là lượt của họ.
    /// </summary>
    public bool MarkPlayerLeft(Guid matchPlayerId)
    {
        var p = Players.FirstOrDefault(x => x.MatchPlayerId == matchPlayerId);
        if (p == null || p.PlayerStatus == PlayerStatus.Left)
            return false;

        bool wasCurrentTurn = CurrentPlayerId == matchPlayerId;
        bool wasSetup = IsSetupPhase;

        // Nếu đang vòng cuối và người rời chưa tới lượt cuối của họ thì giảm 1 lượt cuối
        if (IsFinalRound && !IsGameEnded() && !wasCurrentTurn)
        {
            int dist = GetActiveTurnDistance(CurrentPlayerId, matchPlayerId);
            if (dist > 0 && dist < RemainingFinalTurns)
                RemainingFinalTurns--;
        }

        p.PlayerStatus = PlayerStatus.Left;

        if (p.PendingTickets.Count > 0)
        {
            DestinationTicketDiscardPile.AddRange(p.PendingTickets);
            p.PendingTickets.Clear();
        }

        if (IsSetupPhase && Players
            .Where(x => x.PlayerStatus != PlayerStatus.Left)
            .All(x => x.PendingTickets.Count == 0))
        {
            IsSetupPhase = false;
        }

        int activeRemaining = Players.Count(x => x.PlayerStatus != PlayerStatus.Left);
        if (activeRemaining == 0)
        {
            if (IsFinalRound) RemainingFinalTurns = 0;
        }
        else if (wasCurrentTurn && !IsGameEnded())
        {
            int savedTurn = TurnNumber;
            MoveToNextPlayer();
            if (wasSetup) TurnNumber = savedTurn;
        }

        IncrementStateVersion();
        return true;
    }

    int GetActiveTurnDistance(Guid fromPlayerId, Guid targetPlayerId)
    {
        int startIndex = Players.FindIndex(p => p.MatchPlayerId == fromPlayerId);
        if (startIndex < 0) return -1;

        int distance = 0;
        for (int step = 1; step <= Players.Count; step++)
        {
            int idx = (startIndex + step) % Players.Count;
            var candidate = Players[idx];
            if (candidate.PlayerStatus == PlayerStatus.Left) continue;
            distance++;
            if (candidate.MatchPlayerId == targetPlayerId) return distance;
        }
        return -1;
    }

    public bool IsGameEnded() => IsFinalRound && RemainingFinalTurns <= 0;

    public void IncrementStateVersion() => StateVersion++;
}