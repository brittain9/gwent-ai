using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Native;
using GwentAI.Sim;
using GwentGameplay;
using Newtonsoft.Json.Linq;

namespace GwentAI.Practice
{
    // Replica on the native engine (GWENT_NATIVE_WORKER=1, stage D of
    // the search design): the live game rebuilt in the engine from
    // its seed, decks and recorded moves (st_new, then st_apply_move per move), reaching the
    // position the managed Replica reaches. The answering is Replay.Answer, Replay.Pump and
    // Replica.Reach on the engine's delivery protocol: a scripted seat answers a request the
    // moment the engine delivers it (st_run returns DELIVERED, the state is suspended in the
    // delivery, st_apply_move pushes the move), and Pump answers a request that was already open
    // when its move came up. Every move lands at the same point of the action sequence as in the
    // recorded game, so the shared random generator's draws keep their order.
    public sealed class NativeReplica : IDisposable
    {
        // Updates without a replayed move after which the replay is stuck (Replica.StallUpdates).
        public const int StallUpdates = Replica.StallUpdates;

        private readonly Queue<Move> m_Moves;
        private bool m_Ended;

        public NState State { get; private set; }
        public int Updates { get; private set; }
        public int Applied { get; private set; }

        // What the answering reads of an open request (GwEv, GwRequestInfo).
        private struct Open
        {
            public int Id;
            public ERequestType Type;
            public EPlayerId Target;
            public bool Expired;
            public int CardIdToPlay, MaxCount, SelectedCount;
        }

        public NativeReplica(int seed, string starting, DeckSpec p1, DeckSpec p2, IEnumerable<string> moves)
        {
            JObject match = new JObject
            {
                ["id"] = "replica-" + seed,
                ["seed"] = seed,
                ["starting"] = starting,
                ["p1"] = Seat(p1),
                ["p2"] = Seat(p2),
            };
            State = NState.New(match.ToString(Newtonsoft.Json.Formatting.None), seed, NativeDecks.Of(p1.ToBattleDeck(), p2.ToBattleDeck()));
            m_Moves = new Queue<Move>(moves.Select(Move.Parse));
        }

        private static JObject Seat(DeckSpec deck)
        {
            return new JObject
            {
                ["deck"] = JObject.FromObject(new
                {
                    name = deck.Name,
                    faction = deck.Faction,
                    leader = new { id = deck.Leader.Id },
                    cards = deck.Cards.Select(card => new { id = card.Id, count = card.Count }).ToArray(),
                }),
                ["agent"] = new JObject { ["type"] = "random" },
            };
        }

        // Replays the moves and runs the engine on until the seat's request of this type is open,
        // between updates, as a seat sees it (Replica.Reach). Null when the replay stalls or the
        // game ends first; error says why.
        public NRequest? Reach(EPlayerId seat, ERequestType type, out string error)
        {
            error = null;
            int applied = -1;
            int progressAt = 0;
            while (!m_Ended)
            {
                Update();
                Updates++;
                Pump();
                if (Applied != applied)
                {
                    applied = Applied;
                    progressAt = Updates;
                }
                if (m_Moves.Count == 0 && State.Header.QueuedActions == 0)
                {
                    foreach (NRequest request in State.Requests())
                    {
                        if (request.Player == seat && request.TargetPlayer == seat && !request.Expired && request.Type == type)
                        {
                            return request;
                        }
                    }
                }
                if (Updates - progressAt > StallUpdates)
                {
                    error = m_Moves.Count == 0
                        ? $"the {type} request never opened after {applied} moves; open: " +
                          string.Join(", ", State.Requests().Select(open => $"{open.Type} {open.Player}->{open.TargetPlayer}").ToArray())
                        : $"no request for replayed move {applied}";
                    return null;
                }
            }
            error = $"the game ended after {Applied} moves";
            return null;
        }

        // One update (GameInstance.Update): the engine runs until an update ends, and a request
        // delivered on the way is answered at once if the next recorded moves are the seat's
        // (ScriptedPlayer.OnRequestReceived and OnCardMulligan).
        private void Update()
        {
            int kind = State.Run(1);
            while (kind == NativeEngine.Delivered)
            {
                GwEv ev = State.Ev;
                bool mulligan = ev.Delivery == NativeEngine.DeliveryMulligan;
                if (!mulligan || ev.MaxCount > 0)
                {
                    Answer((EPlayerId)ev.Player, new Open
                    {
                        Id = ev.RequestId, Type = (ERequestType)ev.RequestType, Target = (EPlayerId)ev.TargetPlayer, Expired = ev.Expired != 0,
                        CardIdToPlay = ev.CardIdToPlay, MaxCount = ev.MaxCount, SelectedCount = ev.SelectedCount,
                    });
                }
                kind = State.Run(1);
            }
            if (kind == NativeEngine.Ended)
            {
                m_Ended = true;
            }
        }

        // Replay.Pump: the next move's request, when it is already open.
        private void Pump()
        {
            if (m_Moves.Count == 0)
            {
                return;
            }
            Move move = m_Moves.Peek();
            foreach (NRequest request in State.Requests())
            {
                if (request.Player == move.Player && request.TargetPlayer == move.Player && !request.Expired && move.Answers(request.Type))
                {
                    GwRequestInfo info = State.Info(request.Id, move.Player).Header;
                    Answer(move.Player, new Open
                    {
                        Id = request.Id, Type = request.Type, Target = request.TargetPlayer, Expired = request.Expired,
                        CardIdToPlay = info.CardIdToPlay, MaxCount = info.MaxCount, SelectedCount = info.SelectedCount,
                    });
                    return;
                }
            }
        }

        // Replay.Answer.
        private void Answer(EPlayerId player, Open request)
        {
            if (request.Target != player || request.Expired)
            {
                return;
            }
            NRequest native = new NRequest { Id = request.Id, Type = request.Type, Player = player, TargetPlayer = request.Target };
            int chosen = 0;
            int selected = request.SelectedCount;
            while (m_Moves.Count > 0)
            {
                Move move = m_Moves.Peek();
                if (move.Player != player || !move.Answers(request.Type))
                {
                    return;
                }
                if (request.Type == ERequestType.PlayCard && request.CardIdToPlay != 0 && !AnswersForced(player, request.CardIdToPlay, move))
                {
                    return;
                }
                m_Moves.Dequeue();
                State.ApplyMove(native, move);
                Applied++;
                switch (move.Kind)
                {
                    case EMoveKind.Choose: chosen++; break;
                    case EMoveKind.Unchoose: chosen--; break;
                    case EMoveKind.Target: case EMoveKind.TargetRow: selected++; break;
                    case EMoveKind.Untarget: case EMoveKind.UntargetRow: selected--; break;
                }
                if (move.EndsResponse || (move.Kind == EMoveKind.Choose && chosen == request.MaxCount))
                {
                    return;
                }
                if ((move.Kind == EMoveKind.Target || move.Kind == EMoveKind.TargetRow) && selected == request.MaxCount)
                {
                    if (m_Moves.Count > 0 && m_Moves.Peek().Player == player && m_Moves.Peek().Kind == EMoveKind.FinishTargets)
                    {
                        State.ApplyMove(native, m_Moves.Dequeue());
                        Applied++;
                    }
                    return;
                }
            }
        }

        // Replay.AnswersForced: a forced play takes only its card's move, or a pass when the
        // card has no place.
        private bool AnswersForced(EPlayerId player, int card, Move move)
        {
            if (move.Kind == EMoveKind.Play)
            {
                return move.CardId == card;
            }
            if (move.Kind != EMoveKind.Pass)
            {
                return true;
            }
            List<CardPosition> positions = new List<CardPosition>();
            State.Positions(player, card, positions);
            return positions.Count == 0;
        }

        public void Dispose()
        {
            State?.Dispose();
            State = null;
        }
    }

    // Fingerprint.Of for a native state: the same text (FingerprintText).
    public static class NativeFingerprint
    {
        public static string Of(NState state, EPlayerId observer, NRequest request, ICollection<string> prefix, bool groupPlays, bool neighbourSlots = false)
        {
            GwView header = state.Header;
            EPlayerId other = NativeSeat.OpponentOf(observer);
            NView view = state.View(observer);
            GwPlayer me = observer == EPlayerId.P1 ? header.P1 : header.P2;
            GwPlayer them = observer == EPlayerId.P1 ? header.P2 : header.P1;
            IEnumerable<string> legal = state.Legal(request, prefix, groupPlays, observer, neighbourSlots).Select(step => step.Key);
            return FingerprintText.Compose(header.RoundIndex + 1, request.Type.ToString(), header.QueuedActions != 0, me.Score, them.Score,
                                           view.CountIn(observer, ELocation.Hand), view.CountIn(other, ELocation.Hand),
                                           view.CountIn(observer, ELocation.Deck), view.CountIn(other, ELocation.Deck),
                                           me.Crowns, them.Crowns, me.Passed != 0, them.Passed != 0, legal);
        }
    }
}
