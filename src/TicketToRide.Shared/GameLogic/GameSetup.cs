using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared.Models;

namespace TicketToRide.Shared.GameLogic;

/// <summary>Khởi tạo ván chơi theo luật mục 3. Không dính mạng/DB nên test được độc lập.</summary>
public static class GameSetup
{
    static readonly string[] CardColors = { "RED", "BLUE", "GREEN", "YELLOW", "BLACK", "WHITE", "ORANGE", "PINK" };

    public static GameState Create(MapData map, IReadOnlyList<Guid> accountIds, IReadOnlyList<string> trainColors, Random rng)
    {
        if (accountIds.Count < 2 || accountIds.Count > 4) throw new ArgumentException("Mỗi trận cần 2-4 người chơi");
        if (trainColors.Count < accountIds.Count) throw new ArgumentException("Thiếu màu tàu cho người chơi");

        var gs = new GameState
        {
            MatchId = Guid.NewGuid(),
            TurnNumber = 1,
            IsSetupPhase = true,
            CardsDrawnThisTurn = 0
        };

        gs.Routes = map.Routes.Select(r => new Route
        {
            RouteCode = r.RouteCode,
            CityACode = r.CityACode,
            CityBCode = r.CityBCode,
            ParallelIndex = r.ParallelIndex,
            RouteLength = r.RouteLength,
            ColorCode = r.ColorCode,
        }).ToList();

        for (int i = 0; i < 12; i++)
            foreach (var c in CardColors)
                gs.TrainCardDeck.Add(new TrainCard { CardId = Guid.NewGuid(), ColorCode = c });
        for (int i = 0; i < 14; i++)
            gs.TrainCardDeck.Add(new TrainCard { CardId = Guid.NewGuid(), ColorCode = "LOCOMOTIVE", IsLocomotive = true });
        Shuffle(gs.TrainCardDeck, rng);

        gs.DestinationTicketDeck = map.DestinationTickets.Select(t => new DestinationTicket
        {
            TicketCode = t.TicketCode,
            CityACode = t.CityACode,
            CityBCode = t.CityBCode,
            Points = t.Points,
        }).ToList();
        Shuffle(gs.DestinationTicketDeck, rng);

        for (int i = 0; i < accountIds.Count; i++)
        {
            var p = new Player
            {
                MatchPlayerId = Guid.NewGuid(),
                MatchId = gs.MatchId,
                AccountId = accountIds[i],
                TrainColor = trainColors[i],
                JoinedAtUtc = DateTime.UtcNow,
            };
            for (int k = 0; k < 4 && gs.TrainCardDeck.Count > 0; k++)
                p.AddTrainCard(TakeTop(gs.TrainCardDeck));
            for (int k = 0; k < 3 && gs.DestinationTicketDeck.Count > 0; k++)
                p.PendingTickets.Add(TakeTop(gs.DestinationTicketDeck));
            gs.Players.Add(p);
        }

        int safety = 0;
        do
        {
            gs.TrainCardDiscardPile.AddRange(gs.FaceUpCards);
            gs.FaceUpCards.Clear();
            for (int k = 0; k < 5 && gs.TrainCardDeck.Count > 0; k++)
                gs.FaceUpCards.Add(TakeTop(gs.TrainCardDeck));
            safety++;
        } while (gs.FaceUpCards.Count(c => c.IsLocomotive) >= 3 && gs.TrainCardDeck.Count >= 5 && safety < 20);

        gs.CurrentPlayerId = gs.Players[rng.Next(gs.Players.Count)].MatchPlayerId;
        return gs;
    }

    public static void Shuffle<T>(List<T> list, Random rng)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    public static T TakeTop<T>(List<T> list)
    {
        var x = list[^1];
        list.RemoveAt(list.Count - 1);
        return x;
    }
}