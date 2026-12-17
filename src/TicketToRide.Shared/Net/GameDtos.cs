using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared.Models;

namespace TicketToRide.Shared.Net;

/// <summary>Một tuyến đường trong snapshot. OwnerPlayerId là PlayerId (session), không phải MatchPlayerId.</summary>
public record RouteDto(
    string RouteCode, string CityACode, string CityBCode,
    byte ParallelIndex, byte RouteLength, string? ColorCode, string? OwnerPlayerId);

/// <summary>Người chơi trong snapshot. Bài/vé của người khác được server để rỗng.</summary>
public record PlayerSnapshotDto(
    string PlayerId, Guid MatchPlayerId, string Name, string TrainColor,
    int RouteScore, int RemainingTrains, string Status,
    int HandCount, int TicketCount, int PendingTicketCount,
    List<TrainCard> HandCards, List<DestinationTicket> DestinationTickets, List<DestinationTicket> PendingTickets);

/// <summary>Payload của GAME_SNAPSHOT.</summary>
public record GameSnapshotDto(
    Guid MatchId, long StateVersion, int TurnNumber, string CurrentTurnPlayerId,
    bool IsSetupPhase, bool IsFinalRound, int RemainingFinalTurns, int CardsDrawnThisTurn,
    int TrainDeckCount, int TrainDiscardCount, int TicketDeckCount,
    List<TrainCard> FaceUpCards, List<RouteDto> Routes, List<PlayerSnapshotDto> Players);

/// <summary>Một dòng bảng kết quả cuối trận (cũng dùng cho trường hợp bỏ cuộc).</summary>
public record ResultRowDto(
    int Place, string PlayerId, string Name, int Total,
    int RouteScore = 0, int TicketBonus = 0, int TicketPenalty = 0,
    int LongestRouteLength = 0, int LongestRouteBonus = 0,
    int CompletedTickets = 0, int FailedTickets = 0, bool Forfeited = false);

/// <summary>Payload của STATE_UPDATE (delta sau mỗi action hợp lệ).</summary>
public record StateDeltaDto(
    long StateVersion, string ActorPlayerId, string ActionType, bool TurnEnded,
    string NextTurnPlayerId, bool IsSetupPhase, bool IsFinalRound, int RemainingFinalTurns,
    List<ResultRowDto>? Results);

/// <summary>Payload của GAME_ENDED.</summary>
public record GameEndedPayload(List<ResultRowDto>? Results, object? Snapshot);
