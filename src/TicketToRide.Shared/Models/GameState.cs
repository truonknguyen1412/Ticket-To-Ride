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
            RemainingFinalTurns = Players.Count;
        }
    }

    public bool IsGameEnded() => IsFinalRound && RemainingFinalTurns <= 0;

    public void IncrementStateVersion() => StateVersion++;
}