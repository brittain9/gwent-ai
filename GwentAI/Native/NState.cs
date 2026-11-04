using System;
using System.Collections.Generic;
using GwentAI.Search;
using GwentAI.Sim;
using GwentGameplay;

namespace GwentAI.Native
{
    // The game settings both seats share and every copy of a game keeps
    // (GameInstance.Settings): each seat's starting deck. Belief reads the
    // deck sizes, the opponent's leader and the observer's own list from it.
    public sealed class NativeDecks
    {
        public readonly EFactionId[] Faction = new EFactionId[2];
        public readonly int[] Leader = new int[2];
        // The deck lists in BattleDeck order, by seat index.
        public readonly List<int>[] Cards = { new List<int>(), new List<int>() };

        public static NativeDecks Of(BattleDeck p1, BattleDeck p2)
        {
            NativeDecks decks = new NativeDecks();
            BattleDeck[] both = { p1, p2 };
            for (int i = 0; i < 2; i++)
            {
                decks.Faction[i] = both[i].FactionId;
                decks.Leader[i] = both[i].Leader.TemplateId;
                foreach (CardDefinition card in both[i].Cards)
                {
                    decks.Cards[i].Add(card.TemplateId);
                }
            }
            return decks;
        }

        public int DeckSize(EPlayerId seat)
        {
            return Cards[seat.ToIndex()].Count;
        }
    }

    // A request as the decision code reads it: ARequestAction's header.
    public struct NRequest
    {
        public int Id;
        public ERequestType Type;
        public EPlayerId Player;
        public EPlayerId TargetPlayer;
        public bool Expired;

        public static NRequest Of(GwEv ev)
        {
            return new NRequest
            {
                Id = ev.RequestId, Type = (ERequestType)ev.RequestType, Player = (EPlayerId)ev.Player, TargetPlayer = (EPlayerId)ev.TargetPlayer,
                Expired = ev.Expired != 0,
            };
        }

        public static NRequest Of(GwRequest request)
        {
            return new NRequest
            {
                Id = request.Id, Type = (ERequestType)request.RequestType, Player = (EPlayerId)request.Player,
                TargetPlayer = (EPlayerId)request.TargetPlayer, Expired = request.Expired != 0,
            };
        }

        // SimPlayer.IsMultiStep.
        public bool IsMultiStep => Type == ERequestType.TargetCards || Type == ERequestType.TargetLocations || Type == ERequestType.Choice;
    }

    // One game in the native engine (a GwSt of this thread's engine), with
    // the reads the search makes of it. Reads are cached until the state
    // next changes (run, apply, determinize, clone into it).
    public sealed unsafe class NState : IDisposable
    {
        public uint Handle { get; private set; }
        public NativeDecks Decks { get; private set; }
        // The event of the last st_run.
        public GwEv Ev;
        private readonly IntPtr m_Eng;
        private int m_Version;
        private int m_HeaderVersion = -1;
        private GwView m_Header;
        private readonly NView[] m_Views = new NView[3];
        // st_legal's last list: its version, request and taken keys, so a
        // step from it is applied by index (st_apply) only while it is the
        // state's last list for that request.
        private int m_LegalStamp;

        private NState(IntPtr eng, uint handle, NativeDecks decks)
        {
            m_Eng = eng;
            Handle = handle;
            Decks = decks;
        }

        public static NState New(string settingsJson, int seed, NativeDecks decks)
        {
            IntPtr eng = NativeEngine.Eng;
            uint handle;
            NativeEngine.Check(NativeEngine.st_new(eng, settingsJson, seed, &handle), "st_new");
            return new NState(eng, handle, decks);
        }

        // An exact copy of source (Playout.Clone with the clone fixes) in
        // reuse's slot, or in a new state when reuse is null.
        public static NState Clone(NState source, NState reuse)
        {
            IntPtr eng = NativeEngine.Eng;
            uint handle = reuse?.Handle ?? NativeEngine.StNone;
            NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_clone(eng, source.Handle, &handle), "st_clone");
            NState copy = reuse ?? new NState(eng, handle, source.Decks);
            copy.Handle = handle;
            copy.Decks = source.Decks;
            copy.Ev = default(GwEv);
            copy.Changed();
            return copy;
        }

        public void Dispose()
        {
            if (Handle != NativeEngine.StNone)
            {
                NativeEngine.st_free(m_Eng, Handle);
                Handle = NativeEngine.StNone;
            }
        }

        private void Changed()
        {
            m_Version++;
        }

        public void Trace(string dir, string id, int flags)
        {
            NativeEngine.Check(NativeEngine.st_trace(m_Eng, Handle, dir, id, flags), "st_trace");
        }

        // st_run: at most maxSteps updates; Ev holds the event.
        public int Run(int maxSteps)
        {
            Changed();
            fixed (GwEv* ev = &Ev)
            {
                return NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_run(m_Eng, Handle, maxSteps, ev), "st_run");
            }
        }

        // st_playout: finishes the response under way (taken, in request) with
        // the rollout policy and plays the game on (stage A of the native
        // search). The generators' states go in rng and come back in it.
        public GwPlayoutResult Playout(GwPlayoutSettings settings, int requestId, ICollection<string> taken, ref GwRng rng)
        {
            Changed();
            if (m_Taken.Length < taken.Count)
            {
                m_Taken = new uint[taken.Count * 2];
            }
            int t = 0;
            foreach (string key in taken)
            {
                m_Taken[t++] = NativeEngine.KeyId(key);
            }
            settings.RequestId = requestId;
            settings.NTaken = t;
            GwPlayoutResult result;
            fixed (uint* takenKeys = m_Taken)
            fixed (GwRng* generators = &rng)
            {
                settings.Taken = takenKeys;
                NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_playout(m_Eng, Handle, &settings, generators, &result), "st_playout");
            }
            Ev.Updates = result.Updates;
            return result;
        }

        public int Determinize(GwDeterminize* d)
        {
            Changed();
            return NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_determinize(m_Eng, Handle, d), "st_determinize");
        }

        public List<FaceDownGuess.Trace> CreationHistory(EPlayerId observer, IDictionary<ushort, int> remembered)
        {
            ushort[] ids = new ushort[remembered.Count];
            int[] templates = new int[remembered.Count];
            int index = 0;
            foreach (KeyValuePair<ushort, int> entry in remembered)
            {
                ids[index] = entry.Key;
                templates[index++] = entry.Value;
            }
            fixed (ushort* idsPointer = ids)
            fixed (int* templatesPointer = templates)
            {
                int count = NativeEngine.Check(NativeEngine.st_creation_history(m_Eng, Handle, (int)observer,
                    idsPointer, templatesPointer, ids.Length, null, 0), "st_creation_history");
                GwCreationTrace[] traces = new GwCreationTrace[count];
                fixed (GwCreationTrace* output = traces)
                {
                    int written = NativeEngine.Check(NativeEngine.st_creation_history(m_Eng, Handle, (int)observer,
                        idsPointer, templatesPointer, ids.Length, output, count), "st_creation_history");
                    if (written != count)
                    {
                        throw new InvalidOperationException("Creation history changed between reads");
                    }
                }
                List<FaceDownGuess.Trace> history = new List<FaceDownGuess.Trace>(count);
                foreach (GwCreationTrace trace in traces)
                {
                    history.Add(new FaceDownGuess.Trace
                    {
                        Step = (FaceDownGuess.Step)trace.Step, Card = checked((ushort)trace.Card), Spawner = checked((ushort)trace.Spawner),
                        Creator = trace.Creator, Template = trace.Template, FromHidden = trace.FromHidden != 0, ToHidden = trace.ToHidden != 0,
                    });
                }
                return history;
            }
        }

        private GwRequest[] m_Requests = new GwRequest[8];

        // The open requests, RequestManager.Requests order.
        public List<NRequest> Requests()
        {
            int n;
            while (true)
            {
                fixed (GwRequest* output = m_Requests)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_requests(m_Eng, Handle, output, m_Requests.Length), "st_requests");
                }
                if (n <= m_Requests.Length)
                {
                    break;
                }
                m_Requests = new GwRequest[n];
            }
            List<NRequest> requests = new List<NRequest>(n);
            for (int i = 0; i < n; i++)
            {
                requests.Add(NRequest.Of(m_Requests[i]));
            }
            return requests;
        }

        // --- Moves ------------------------------------------------------------

        private uint[] m_Taken = new uint[8];
        private uint[] m_Keys = new uint[64];
        private GwOption[] m_Options = new GwOption[64];

        // Actions.Legal(request, its seat, taken, groupPlays, observer, neighbourSlots) as
        // GameActions (NativeStep); observer 0: the acting seat. neighbourSlots
        // (SearchSettings.NeighbourSlots, :nb): a play also lists the slots beside the
        // player's own units that read their neighbours.
        public List<GameAction> Legal(NRequest request, ICollection<string> taken, bool groupPlays, EPlayerId observer = 0, bool neighbourSlots = false)
        {
            int n = LegalCount(request, taken, groupPlays, observer, neighbourSlots);
            int stamp = m_LegalStamp;
            List<GameAction> actions = new List<GameAction>(n);
            for (int i = 0; i < n; i++)
            {
                actions.Add(Step(request, i, m_Keys[i], m_Options[i], stamp));
            }
            return actions;
        }

        // The number of steps of Legal, without building them.
        public int LegalCount(NRequest request, ICollection<string> taken, bool groupPlays, EPlayerId observer = 0, bool neighbourSlots = false)
        {
            if (m_Taken.Length < taken.Count)
            {
                m_Taken = new uint[taken.Count * 2];
            }
            int t = 0;
            foreach (string key in taken)
            {
                m_Taken[t++] = NativeEngine.KeyId(key);
            }
            int n;
            while (true)
            {
                fixed (uint* takenKeys = m_Taken)
                fixed (uint* keys = m_Keys)
                fixed (GwOption* options = m_Options)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_legal(m_Eng, Handle, request.Id, takenKeys, t, groupPlays ? 1 : 0, (int)observer, neighbourSlots ? 1 : 0, keys, options,
                                                                  m_Keys.Length), "st_legal");
                }
                if (n <= m_Keys.Length)
                {
                    break;
                }
                m_Keys = new uint[n * 2];
                m_Options = new GwOption[n * 2];
            }
            m_LegalStamp = ++s_Stamps;
            return n;
        }

        private static int s_Stamps;

        private NativeStep Step(NRequest request, int index, uint key, GwOption option, int stamp)
        {
            OptionKind kind = (OptionKind)option.Kind;
            NativeStep step = new NativeStep
            {
                Key = NativeEngine.KeyText(key), KeyId = key, LegalIndex = index, Stamp = stamp, RequestId = request.Id,
                Kind = kind, CardId = option.CardId, Side = (EPlayerId)option.Side, Location = (ELocation)option.Location, Index = option.Index,
                Hidden = option.Hidden != 0,
            };
            if (option.HasMove != 0)
            {
                step.Move = new Move { Player = request.TargetPlayer, Kind = MoveKind(kind, request.Type), CardId = (ushort)option.CardId };
                if (kind == OptionKind.Play || kind == OptionKind.Row)
                {
                    step.Move.Position = new CardPosition(step.Side, step.Location, kind == OptionKind.Row ? 0 : step.Index);
                }
            }
            return step;
        }

        private static EMoveKind MoveKind(OptionKind kind, ERequestType request)
        {
            switch (kind)
            {
                case OptionKind.Pass: return EMoveKind.Pass;
                case OptionKind.Play: return EMoveKind.Play;
                case OptionKind.Target: return EMoveKind.Target;
                case OptionKind.Row: return EMoveKind.TargetRow;
                case OptionKind.Choice: return EMoveKind.Choose;
                case OptionKind.Mulligan: return EMoveKind.Mulligan;
                case OptionKind.Keep: return EMoveKind.FinishMulligan;
                case OptionKind.Done: return request == ERequestType.Choice ? EMoveKind.FinishChoice : EMoveKind.FinishTargets;
                default: throw new ArgumentException("No move for a " + kind + " step");
            }
        }

        // Applies a step with a move (Move.Apply, the seat's Ask* call) to
        // the request; true when it ends the response. A step from the
        // state's last legal list for this request goes by its index; any
        // other (a prefix step chosen on another state, or a step whose list
        // a later Legal replaced, as the economy tie-break's) is found again
        // by its key among the steps legal after `taken`. groupPlays,
        // observer and neighbourSlots are the arguments of the Legal the step
        // came from: a list without the neighbour slots lacks the steps that
        // only they add.
        public bool Apply(NRequest request, GameAction step, ICollection<string> taken, bool groupPlays, EPlayerId observer = 0, bool neighbourSlots = false)
        {
            NativeStep native = step as NativeStep;
            int index;
            if (native != null && native.Stamp == m_LegalStamp && native.RequestId == request.Id)
            {
                index = native.LegalIndex;
            }
            else
            {
                index = IndexOf(request, step.Key, taken, groupPlays, observer, neighbourSlots);
            }
            Changed();
            return NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_apply(m_Eng, Handle, request.Id, index), "st_apply") != 0;
        }

        private int IndexOf(NRequest request, string key, ICollection<string> taken, bool groupPlays, EPlayerId observer, bool neighbourSlots)
        {
            int n = LegalCount(request, taken, groupPlays, observer, neighbourSlots);
            uint id = NativeEngine.KeyId(key);
            for (int i = 0; i < n; i++)
            {
                if (m_Keys[i] == id)
                {
                    return i;
                }
            }
            throw new InvalidOperationException($"Step {key} is not legal for request {request.Id} after [{string.Join(" | ", new List<string>(taken).ToArray())}]");
        }

        // A play built from a card and a position, or a pass
        // (Rollout.Play draws them without a legal list).
        public bool ApplyMove(NRequest request, Move move)
        {
            Changed();
            return NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_apply_move(m_Eng, Handle, request.Id, (int)move.Kind, move.CardId, (int)move.Position.PlayerId,
                                                                 (int)move.Position.Location, move.Position.Index), "st_apply_move") != 0;
        }

        private ushort[] m_Ids = new ushort[32];
        private GwPos[] m_Positions = new GwPos[32];

        // Actions.PlayableCards(request, its seat): card ids.
        public List<int> Playable(NRequest request, out bool canPass)
        {
            int n, pass;
            while (true)
            {
                fixed (ushort* ids = m_Ids)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_playable(m_Eng, Handle, request.Id, ids, m_Ids.Length, &pass), "st_playable");
                }
                if (n <= m_Ids.Length)
                {
                    break;
                }
                m_Ids = new ushort[n * 2];
            }
            canPass = pass != 0;
            List<int> cards = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                cards.Add(m_Ids[i]);
            }
            return cards;
        }

        // Actions.Positions(card, seat), into positions.
        public void Positions(EPlayerId seat, int card, List<CardPosition> positions)
        {
            positions.Clear();
            int n;
            while (true)
            {
                fixed (GwPos* output = m_Positions)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_positions(m_Eng, Handle, (int)seat, card, output, m_Positions.Length), "st_positions");
                }
                if (n <= m_Positions.Length)
                {
                    break;
                }
                m_Positions = new GwPos[n * 2];
            }
            for (int i = 0; i < n; i++)
            {
                positions.Add(new CardPosition((EPlayerId)m_Positions[i].Player, (ELocation)m_Positions[i].Location, m_Positions[i].Index));
            }
        }

        // A request's payload, with its
        // shown choice copies as `seat` sees them.
        public NRequestInfo Info(int requestId, EPlayerId seat)
        {
            if (m_InfoVersion == m_Version && m_Info.Header.Id == requestId && m_InfoSeat == seat)
            {
                return m_Info;
            }
            NRequestInfo info = new NRequestInfo();
            GwChoiceCard[] choices = new GwChoiceCard[8];
            GwRequestInfo header;
            int n;
            while (true)
            {
                fixed (GwChoiceCard* output = choices)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_request_info(m_Eng, Handle, requestId, (int)seat, &header, output, choices.Length),
                                           "st_request_info");
                }
                if (n <= choices.Length)
                {
                    break;
                }
                choices = new GwChoiceCard[n];
            }
            info.Header = header;
            info.Choices = new GwChoiceCard[n];
            Array.Copy(choices, info.Choices, n);
            m_Info = info;
            m_InfoSeat = seat;
            m_InfoVersion = m_Version;
            return info;
        }

        private NRequestInfo m_Info;
        private EPlayerId m_InfoSeat;
        private int m_InfoVersion = -1;

        // --- Reads ------------------------------------------------------------

        // The view's scalars (no cards).
        public GwView Header
        {
            get
            {
                if (m_HeaderVersion != m_Version)
                {
                    fixed (GwView* view = &m_Header)
                    {
                        NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_view(m_Eng, Handle, 1, view, null, 0), "st_view");
                    }
                    m_HeaderVersion = m_Version;
                }
                return m_Header;
            }
        }

        // The board with each card's visibility to `seat`.
        public NView View(EPlayerId seat)
        {
            int i = seat.ToIndex() + 1;
            NView view = m_Views[i] ?? (m_Views[i] = new NView(this, seat));
            if (view.Version != m_Version)
            {
                view.Read(m_Eng, Handle, m_Version);
            }
            return view;
        }

        // Location.Cards ids in list order.
        public List<int> Zone(EPlayerId player, ELocation location)
        {
            int n;
            while (true)
            {
                fixed (ushort* ids = m_Ids)
                {
                    n = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_zone(m_Eng, Handle, (int)player, (int)location, ids, m_Ids.Length), "st_zone");
                }
                if (n <= m_Ids.Length)
                {
                    break;
                }
                m_Ids = new ushort[n * 2];
            }
            List<int> cards = new List<int>(n);
            for (int i = 0; i < n; i++)
            {
                cards.Add(m_Ids[i]);
            }
            return cards;
        }

        public GwResult Result()
        {
            GwResult result;
            NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_result(m_Eng, Handle, &result), "st_result");
            return result;
        }

        private ushort[] m_RememberedIds = new ushort[16];
        private int[] m_RememberedTemplates = new int[16];

        // StateEncoder.Encode into `into` (the nets' integers).
        public void Encode(EPlayerId seat, IDictionary<ushort, int> remembered, bool roundStart, bool fullState, GwentAI.Learn.EncodedState into)
        {
            int n = 0;
            if (remembered != null)
            {
                if (m_RememberedIds.Length < remembered.Count)
                {
                    m_RememberedIds = new ushort[remembered.Count * 2];
                    m_RememberedTemplates = new int[remembered.Count * 2];
                }
                foreach (KeyValuePair<ushort, int> card in remembered)
                {
                    m_RememberedIds[n] = card.Key;
                    m_RememberedTemplates[n] = card.Value;
                    n++;
                }
            }
            int flags = (roundStart ? NativeEngine.EncodeRoundStart : 0) | (fullState ? NativeEngine.EncodeFullState : 0);
            while (true)
            {
                int capacity = into.Cards.Length / NativeEngine.EncodeCardFields;
                int count;
                fixed (ushort* ids = m_RememberedIds)
                fixed (int* templates = m_RememberedTemplates)
                fixed (int* globals = into.Globals)
                fixed (int* cards = into.Cards)
                {
                    count = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_encode(m_Eng, Handle, (int)seat, flags, ids, templates, n, globals, cards, capacity),
                                               "st_encode");
                }
                if (count <= capacity)
                {
                    into.CardCount = count;
                    return;
                }
                into.Cards = new int[count * 2 * NativeEngine.EncodeCardFields];
            }
        }
    }

    // A request's payload (st_request_info).
    public sealed class NRequestInfo
    {
        public GwRequestInfo Header;
        public GwChoiceCard[] Choices;
    }

    // A step of st_legal: a GameAction with the native card's id in place of
    // the client's Card, and its place in the list it came from.
    public sealed class NativeStep : GameAction
    {
        public uint KeyId;
        public int LegalIndex;
        public int Stamp;
        public int RequestId;
        // The card the step names (0: none, or hidden from the observer).
        public int CardId;
    }

    // One seat's view of a state's cards (st_view): every registered card,
    // CardManager.AllCards order, with its visibility to the seat.
    public sealed unsafe class NView
    {
        public readonly EPlayerId Seat;
        public int Version = -1;
        public GwView Header;
        public GwCard[] Cards = new GwCard[96];
        public int Count;
        // Slot in Cards by card id; -1 for none.
        private int[] m_ById = new int[128];
        private readonly NState m_State;

        public NView(NState state, EPlayerId seat)
        {
            m_State = state;
            Seat = seat;
        }

        public void Read(IntPtr eng, uint handle, int version)
        {
            int total;
            while (true)
            {
                fixed (GwView* view = &Header)
                fixed (GwCard* cards = Cards)
                {
                    total = NativeEngine.Check(PhaseClock.Start(), NativeEngine.st_view(eng, handle, (int)Seat, view, cards, Cards.Length), "st_view");
                }
                if (total <= Cards.Length)
                {
                    break;
                }
                Cards = new GwCard[total * 2];
            }
            Count = total;
            for (int i = 0; i < m_ById.Length; i++)
            {
                m_ById[i] = -1;
            }
            for (int i = 0; i < total; i++)
            {
                int id = Cards[i].Id;
                if (id >= m_ById.Length)
                {
                    int[] grown = new int[Math.Max(m_ById.Length * 2, id + 1)];
                    for (int k = 0; k < grown.Length; k++)
                    {
                        grown[k] = k < m_ById.Length ? m_ById[k] : -1;
                    }
                    m_ById = grown;
                }
                m_ById[id] = i;
            }
            Version = version;
        }

        public bool Has(int id)
        {
            return id > 0 && id < m_ById.Length && m_ById[id] >= 0;
        }

        // The card with this id; throws for an id the state does not hold.
        public GwCard Card(int id)
        {
            if (!Has(id))
            {
                throw new ArgumentException($"No registered card {id} in the native state");
            }
            return Cards[m_ById[id]];
        }

        public GwPlayer Player(EPlayerId id)
        {
            return id == EPlayerId.P1 ? Header.P1 : Header.P2;
        }

        public static bool Settled(GwCard card)
        {
            return (card.Flags & (NativeEngine.InExecutionStack | NativeEngine.WaitingToDie)) == 0;
        }

        public bool Visible(GwCard card)
        {
            return (card.Flags & NativeEngine.VisibleToSeat) != 0;
        }

        // The ids of a zone in Location.Cards order, every entry.
        public List<int> Zone(EPlayerId player, ELocation location)
        {
            return m_State.Zone(player, location);
        }

        // BoardManager.GetCardsInLocation(players, locations): board sides P1
        // then P2, each side's Locations in array order (Leader, Hand, Melee,
        // Ranged, Siege, Graveyard, Deck, Void), each zone in list order, cards
        // in the execution stack or waiting to die left out.
        private static readonly ELocation[] s_SideOrder =
        {
            ELocation.Leader, ELocation.Hand, ELocation.Melee, ELocation.Ranged, ELocation.Siege, ELocation.Graveyard, ELocation.Deck, ELocation.Void,
        };

        public List<GwCard> InLocation(EPlayerId players, ELocation locations, bool onlyPlayable = false)
        {
            List<GwCard> list = new List<GwCard>(32);
            foreach (EPlayerId side in new[] { EPlayerId.P1, EPlayerId.P2 })
            {
                if ((side & players) == 0)
                {
                    continue;
                }
                foreach (ELocation location in s_SideOrder)
                {
                    if ((location & locations) == 0)
                    {
                        continue;
                    }
                    foreach (int id in Zone(side, location))
                    {
                        GwCard card = Card(id);
                        if (Settled(card) && (!onlyPlayable || (card.Flags & NativeEngine.CanBePlayed) != 0))
                        {
                            list.Add(card);
                        }
                    }
                }
            }
            return list;
        }

        public int CountIn(EPlayerId player, ELocation location, bool onlyPlayable = false)
        {
            return InLocation(player, location, onlyPlayable).Count;
        }
    }
}
