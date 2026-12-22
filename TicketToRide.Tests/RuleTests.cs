using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Models;
using Xunit;

namespace TicketToRide.Tests;

public class RuleTests
{
    static readonly Random Rng = new(1);

    // Ván tối giản tự dựng: không phụ thuộc map.json hay xáo bài ngẫu nhiên
    static GameState Game(int players = 2)
    {
        var gs = new GameState { IsSetupPhase = false, TurnNumber = 1 };
        for (int i = 0; i < players; i++) gs.Players.Add(new Player { MatchPlayerId = Guid.NewGuid() });
        gs.CurrentPlayerId = gs.Players[0].MatchPlayerId;
        gs.TrainCardDeck.AddRange(Cards("BLUE", 20));
        gs.FaceUpCards.AddRange(Cards("GREEN", 5));
        return gs;
    }

    static List<TrainCard> Cards(string color, int n) => Enumerable.Range(0, n)
        .Select(_ => new TrainCard { CardId = Guid.NewGuid(), ColorCode = color, IsLocomotive = color == "LOCOMOTIVE" })
        .ToList();

    static Route AddRoute(GameState gs, string code, string a, string b, byte len, string? color = null)
    {
        var r = new Route { RouteCode = code, CityACode = a, CityBCode = b, RouteLength = len, ColorCode = color };
        gs.Routes.Add(r);
        return r;
    }

    static DestinationTicket Ticket(string code, string a, string b, int points = 5) =>
        new() { TicketCode = code, CityACode = a, CityBCode = b, Points = points };

    static ActionResult Claim(GameState gs, string code, List<TrainCard> cards)
    {
        var p = gs.GetCurrentPlayer();
        p.HandCards.AddRange(cards);
        return RouteRules.TryClaim(gs, p.MatchPlayerId, code, cards.Select(c => c.CardId).ToList(), Rng);
    }

    // ----- Rút bài -----
    [Fact]
    public void Draw_TwoCards_EndsTurn()
    {
        var gs = Game();
        var p = gs.GetCurrentPlayer();
        Assert.False(TrainCardRules.DrawFromDeck(gs, p.MatchPlayerId, Rng).TurnEnded);
        Assert.True(TrainCardRules.DrawFromDeck(gs, p.MatchPlayerId, Rng).TurnEnded);
        Assert.Equal(2, p.HandCards.Count);
        Assert.Equal(gs.Players[1].MatchPlayerId, gs.CurrentPlayerId);
    }

    [Fact]
    public void Draw_FaceUpLocomotiveFirst_EndsTurn()
    {
        var gs = Game();
        gs.FaceUpCards[0] = Cards("LOCOMOTIVE", 1)[0];
        Assert.True(TrainCardRules.DrawFaceUp(gs, gs.CurrentPlayerId, 0, Rng).TurnEnded);
    }

    [Fact]
    public void Draw_FaceUpLocomotiveSecond_Rejected()
    {
        var gs = Game();
        var id = gs.CurrentPlayerId;
        TrainCardRules.DrawFromDeck(gs, id, Rng);
        gs.FaceUpCards[0] = Cards("LOCOMOTIVE", 1)[0];
        Assert.Equal("LOCOMOTIVE_NOT_ALLOWED", TrainCardRules.DrawFaceUp(gs, id, 0, Rng).ErrorCode);
    }

    [Fact]
    public void Draw_WrongPlayer_Rejected()
    {
        var gs = Game();
        Assert.Equal("NOT_YOUR_TURN", TrainCardRules.DrawFromDeck(gs, gs.Players[1].MatchPlayerId, Rng).ErrorCode);
    }

    [Fact]
    public void Draw_EmptyDeck_ReshufflesDiscard()
    {
        var gs = Game();
        gs.TrainCardDiscardPile.AddRange(gs.TrainCardDeck);
        gs.TrainCardDeck.Clear();
        Assert.True(TrainCardRules.DrawFromDeck(gs, gs.CurrentPlayerId, Rng).Ok);
        Assert.Empty(gs.TrainCardDiscardPile);
    }

    // ----- Chiếm tuyến -----
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 7)]
    [InlineData(5, 10)]
    [InlineData(6, 15)]
    public void Claim_Valid_UpdatesScoreAndTrains(byte len, int points)
    {
        var gs = Game();
        var p = gs.GetCurrentPlayer();
        AddRoute(gs, "R1", "A", "B", len, "RED");
        Assert.True(Claim(gs, "R1", Cards("RED", len)).Ok);
        Assert.Equal(points, p.RouteScore);
        Assert.Equal(45 - len, p.RemainingTrains);
        Assert.Empty(p.HandCards);
    }

    [Theory]
    [InlineData("BLUE", 2, "WRONG_COLOR")]
    [InlineData("RED", 1, "INVALID_CARD_COUNT")]
    public void Claim_BadCards_Rejected(string color, int count, string error)
    {
        var gs = Game();
        AddRoute(gs, "R1", "A", "B", 2, "RED");
        Assert.Equal(error, Claim(gs, "R1", Cards(color, count)).ErrorCode);
        Assert.False(gs.Routes[0].IsClaimed());
    }

    [Fact]
    public void Claim_GrayRoute_MixedColorsRejected_LocomotiveAccepted()
    {
        var gs = Game();
        AddRoute(gs, "R1", "A", "B", 2);
        var mixed = Cards("RED", 1).Concat(Cards("BLUE", 1)).ToList();
        Assert.Equal("MIXED_COLORS", Claim(gs, "R1", mixed).ErrorCode);
        var ok = Cards("RED", 1).Concat(Cards("LOCOMOTIVE", 1)).ToList();
        Assert.True(Claim(gs, "R1", ok).Ok);
    }

    [Fact]
    public void Claim_NotEnoughTrains_Rejected()
    {
        var gs = Game();
        gs.GetCurrentPlayer().UpdateRemainingTrains(1);
        AddRoute(gs, "R1", "A", "B", 2);
        Assert.Equal("NOT_ENOUGH_TRAINS", Claim(gs, "R1", Cards("RED", 2)).ErrorCode);
    }

    [Theory]
    [InlineData(3, false, "DOUBLE_ROUTE_BLOCKED")]
    [InlineData(4, false, "")]
    [InlineData(4, true, "DOUBLE_ROUTE_SAME_PLAYER")]
    public void Claim_DoubleRoute(int players, bool samePlayer, string error)
    {
        var gs = Game(players);
        var owner = gs.Players[samePlayer ? 0 : 1].MatchPlayerId;
        AddRoute(gs, "R1", "A", "B", 1).SetOwner(owner);
        AddRoute(gs, "R2", "B", "A", 1);
        Assert.Equal(error, Claim(gs, "R2", Cards("RED", 1)).ErrorCode);
    }

    // ----- Vé đích -----
    [Fact]
    public void Tickets_KeepOne_DiscardsRestAndEndsTurn()
    {
        var gs = Game();
        var p = gs.GetCurrentPlayer();
        gs.DestinationTicketDeck.AddRange(new[] { Ticket("T1", "A", "B"), Ticket("T2", "A", "C"), Ticket("T3", "B", "C") });
        Assert.True(TicketRules.DrawTickets(gs, p.MatchPlayerId, Rng).Ok);
        Assert.Equal("MUST_KEEP_ONE", TicketRules.KeepTickets(gs, p.MatchPlayerId, Array.Empty<string>()).ErrorCode);
        Assert.Equal("INVALID_TICKET", TicketRules.KeepTickets(gs, p.MatchPlayerId, new[] { "XX" }).ErrorCode);
        Assert.True(TicketRules.KeepTickets(gs, p.MatchPlayerId, new[] { "T1" }).TurnEnded);
        Assert.Single(p.DestinationTickets);
        Assert.Equal(2, gs.DestinationTicketDiscardPile.Count);
    }

    [Fact]
    public void Tickets_NoneLeft_Rejected()
    {
        var gs = Game();
        Assert.Equal("NO_TICKETS", TicketRules.DrawTickets(gs, gs.CurrentPlayerId, Rng).ErrorCode);
    }

    // ----- Tính điểm -----
    [Fact]
    public void Score_TicketsAndLongestRoute()
    {
        var gs = Game();
        var a = gs.Players[0];
        AddRoute(gs, "R1", "A", "B", 2).SetOwner(a.MatchPlayerId);
        AddRoute(gs, "R2", "B", "C", 3).SetOwner(a.MatchPlayerId);
        a.UpdateRouteScore(6);
        a.DestinationTickets.Add(Ticket("T1", "A", "C", 8));
        a.DestinationTickets.Add(Ticket("T2", "A", "D", 5));

        var r = Scoring.Compute(gs).Single(x => x.MatchPlayerId == a.MatchPlayerId);
        Assert.Equal(8, r.TicketBonus);
        Assert.Equal(5, r.TicketPenalty);
        Assert.Equal(5, r.LongestRouteLength);
        Assert.Equal(10, r.LongestRouteBonus);
        Assert.Equal(6 + 8 - 5 + 10, r.Total);
    }

    [Fact]
    public void Score_LongestRoute_LoopUsesEachRouteOnce()
    {
        var gs = Game();
        var id = gs.Players[0].MatchPlayerId;
        AddRoute(gs, "R1", "A", "B", 1).SetOwner(id);
        AddRoute(gs, "R2", "B", "C", 2).SetOwner(id);
        AddRoute(gs, "R3", "C", "A", 3).SetOwner(id);
        Assert.Equal(6, Scoring.LongestTrail(gs, id));
    }

    [Fact]
    public void Score_FullTie_SamePlaceAndBothGetBonus()
    {
        var gs = Game();
        AddRoute(gs, "R1", "A", "B", 2).SetOwner(gs.Players[0].MatchPlayerId);
        AddRoute(gs, "R2", "C", "D", 2).SetOwner(gs.Players[1].MatchPlayerId);
        var rows = Scoring.Compute(gs);
        Assert.True(rows.All(r => r.Place == 1 && r.LongestRouteBonus == 10));
    }
    [Fact]
    public void Score_Tie_LongerTrailRanksHigher()
    {
        var gs = Game(3);
        var ids = gs.Players.Select(p => p.MatchPlayerId).ToList();
        AddRoute(gs, "R1", "A", "B", 6).SetOwner(ids[0]); // người nhận thưởng tuyến dài nhất
        AddRoute(gs, "R2", "C", "D", 2).SetOwner(ids[1]);
        AddRoute(gs, "R3", "E", "F", 3).SetOwner(ids[2]);
        gs.Players[1].UpdateRouteScore(5);
        gs.Players[2].UpdateRouteScore(5);

        var rows = Scoring.Compute(gs);
        Assert.Equal(2, rows.Single(r => r.MatchPlayerId == ids[2]).Place);
        Assert.Equal(3, rows.Single(r => r.MatchPlayerId == ids[1]).Place);
    }
    // ----- Kết thúc ván -----
    [Fact]
    public void End_TwoTrainsLeft_EveryPlayerGetsOneMoreTurn()
    {
        var gs = Game(3);
        gs.GetCurrentPlayer().UpdateRemainingTrains(3);
        AddRoute(gs, "R1", "A", "B", 1);
        Claim(gs, "R1", Cards("RED", 1));
        Assert.True(gs.IsFinalRound);

        for (int turn = 0; turn < 3; turn++)
        {
            Assert.False(gs.IsGameEnded());
            var id = gs.CurrentPlayerId;
            TrainCardRules.DrawFromDeck(gs, id, Rng);
            TrainCardRules.DrawFromDeck(gs, id, Rng);
        }
        Assert.True(gs.IsGameEnded());
        Assert.NotNull(GameFlow.GetResults(gs));
        Assert.Equal("GAME_ENDED", TrainCardRules.DrawFromDeck(gs, gs.CurrentPlayerId, Rng).ErrorCode);
    }

    [Fact]
    public void End_ThreeTrainsLeft_NoFinalRound()
    {
        var gs = Game();
        gs.GetCurrentPlayer().UpdateRemainingTrains(4);
        AddRoute(gs, "R1", "A", "B", 1);
        Claim(gs, "R1", Cards("RED", 1));
        Assert.False(gs.IsFinalRound);
        Assert.Null(GameFlow.GetResults(gs));
    }
}