using System;
using System.Collections.Generic;
using System.Linq;

namespace GwentAI.Practice
{
    // How the Practice opponent's deck is dealt (GWENT_AI_DEAL;
    // the client integration "Deal modes"):
    //   roster    (the default, also without the variable) the deck
    //             population as a ladder deals opponents (Roster.Draw): the
    //             same draw from the same random stream as before the modes;
    //   mirror    the human's own deck, card for card: an equal-deck game;
    //   surprise  any deck of the whole roster, every layer and every tier
    //             set, the profile's own tagged decks and the last opponent
    //             included, a faction drawn evenly first. For fun: the record
    //             says so, and validation readers leave it out by default.
    // The AI's belief about the human's deck is the same in every mode (the
    // roster's prior layers): in mirror it does not assume the human plays
    // its list, though the human knows the AI's.
    //
    // This half is engine-free, so GwentAI.Tests checks it; the half that
    // sets the client's deck is DealModes.Game.cs.
    public enum DealMode
    {
        Roster,
        Mirror,
        Surprise,
    }

    public static partial class DealModes
    {
        public const string Variable = "GWENT_AI_DEAL";

        // A game record's `deal`: how its AI deck came to be.
        public const string RosterDeal = "roster";
        public const string MirrorDeal = "mirror";
        public const string SurpriseDeal = "surprise";
        public const string ArenaDeal = "arena";
        // The client's own Practice deck: no roster installed,
        // GWENT_PRACTICE_DECKS=practice, or no roster deck qualified.
        public const string ClientDeal = "client";

        // The mode a value names: roster when unset or empty; an unknown name
        // is refused, so a typo never deals another way unseen.
        public static DealMode Parse(string value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case null:
                case "":
                case RosterDeal:
                    return DealMode.Roster;
                case MirrorDeal:
                    return DealMode.Mirror;
                case SurpriseDeal:
                    return DealMode.Surprise;
                default:
                    throw new ArgumentException($"{Variable}={value}: one of {RosterDeal}, {MirrorDeal}, {SurpriseDeal}");
            }
        }

        public static DealMode Current => Parse(Environment.GetEnvironmentVariable(Variable));

        // The mode's name, as GWENT_AI_DEAL spells it.
        public static string Name(DealMode mode)
        {
            return mode == DealMode.Mirror ? MirrorDeal : mode == DealMode.Surprise ? SurpriseDeal : RosterDeal;
        }

        // The start line's words for a mode; empty for the default, roster.
        public static string Describe(DealMode mode)
        {
            return mode == DealMode.Mirror ? "; deal mirror: the AI plays your own deck"
                : mode == DealMode.Surprise ? "; deal surprise: any roster deck, a faction drawn evenly"
                : "";
        }

        // The surprise deck among decks of these factions (one entry per deck,
        // in the roster's order): a faction drawn evenly among those present,
        // then a deck evenly within it, two draws of the generator. The
        // factions are taken in ordinal order, so the draw does not depend on
        // the roster's file order beyond the decks of a faction. -1 when there
        // is no deck.
        public static int Surprise(IList<string> factions, Random random)
        {
            if (factions.Count == 0)
            {
                return -1;
            }
            List<string> present = factions.Distinct().OrderBy(faction => faction, StringComparer.Ordinal).ToList();
            string faction = present[random.Next(present.Count)];
            List<int> decks = Enumerable.Range(0, factions.Count).Where(i => factions[i] == faction).ToList();
            return decks[random.Next(decks.Count)];
        }
    }
}
