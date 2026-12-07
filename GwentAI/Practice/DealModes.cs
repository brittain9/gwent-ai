using System;
using System.Collections.Generic;
using System.Linq;

namespace GwentAI.Practice
{
    // How the Practice / Casual opponent's deck is dealt (GWENT_AI_DEAL):
    //   ultra-meta    top tournament / Tier 1 / High Tier 2 meta lists, faction-balanced;
    //   meta          (the default, also without the variable) all competitive meta lists
    //                 (Tier 1-3 + Tournament), faction-balanced, never low/tutorial decks;
    //   meta-variants meta, netdeck, and variant decks, faction-balanced, never low/tutorial;
    //   off-meta      creative netdeck and meme lists, faction-balanced, never low/tutorial;
    //   all           every roster deck (including low/meme/client assets), faction-balanced;
    //   mirror        the human's own deck, card for card.
    // Legacy values "roster" (-> meta) and "surprise" (-> all) remain accepted so existing
    // playtest files never fail to parse.
    //
    // This half is engine-free, so GwentAI.Tests checks it; the half that sets the client's
    // deck is DealModes.Game.cs.
    public enum DealMode
    {
        UltraMeta,
        Meta,
        MetaVariants,
        OffMeta,
        All,
        Mirror,
    }

    public static partial class DealModes
    {
        public const string Variable = "GWENT_AI_DEAL";

        // The 6 selectable deck strength filter modes (in Settings > Mod switcher order).
        public const string UltraMetaDeal = "ultra-meta";
        public const string MetaDeal = "meta";
        public const string MetaVariantsDeal = "meta-variants";
        public const string OffMetaDeal = "off-meta";
        public const string AllDeal = "all";
        public const string MirrorDeal = "mirror";

        // Legacy names retained for backwards-compatible parsing and historical records.
        public const string RosterDeal = "roster";
        public const string SurpriseDeal = "surprise";

        // Non-Practice / special deal record names.
        public const string ArenaDeal = "arena";
        public const string RankedDeal = "ranked";
        // The client's own Practice deck: no roster installed,
        // GWENT_PRACTICE_DECKS=practice, or no roster deck qualified.
        public const string ClientDeal = "client";

        public static readonly string[] Choices =
        {
            UltraMetaDeal, MetaDeal, MetaVariantsDeal, OffMetaDeal, AllDeal, MirrorDeal,
        };

        public static readonly string[] ChoiceLabels =
        {
            "Ultra Meta", "Meta", "Meta + Variants", "Off-meta", "All decks", "Copy my deck",
        };

        // The mode a value names: meta when unset or empty; legacy "roster" -> Meta,
        // "surprise" -> All; an unknown name is refused so a typo never deals another way unseen.
        public static DealMode Parse(string value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case null:
                case "":
                case MetaDeal:
                case RosterDeal:
                    return DealMode.Meta;
                case UltraMetaDeal:
                    return DealMode.UltraMeta;
                case MetaVariantsDeal:
                    return DealMode.MetaVariants;
                case OffMetaDeal:
                    return DealMode.OffMeta;
                case AllDeal:
                case SurpriseDeal:
                    return DealMode.All;
                case MirrorDeal:
                    return DealMode.Mirror;
                default:
                    throw new ArgumentException($"{Variable}={value}: one of {string.Join(", ", Choices)}");
            }
        }

        // Safe resolver for UI / ModSettings readers: falls back to Meta on unrecognized values.
        public static DealMode Resolve(string value)
        {
            switch (value?.Trim().ToLowerInvariant())
            {
                case UltraMetaDeal:
                    return DealMode.UltraMeta;
                case MetaVariantsDeal:
                    return DealMode.MetaVariants;
                case OffMetaDeal:
                    return DealMode.OffMeta;
                case AllDeal:
                case SurpriseDeal:
                    return DealMode.All;
                case MirrorDeal:
                    return DealMode.Mirror;
                default:
                    return DealMode.Meta;
            }
        }

        public static DealMode Current => Parse(Environment.GetEnvironmentVariable(Variable));

        // The mode's canonical name, as GWENT_AI_DEAL spells it.
        public static string Name(DealMode mode)
        {
            switch (mode)
            {
                case DealMode.UltraMeta:
                    return UltraMetaDeal;
                case DealMode.MetaVariants:
                    return MetaVariantsDeal;
                case DealMode.OffMeta:
                    return OffMetaDeal;
                case DealMode.All:
                    return AllDeal;
                case DealMode.Mirror:
                    return MirrorDeal;
                default:
                    return MetaDeal;
            }
        }

        // The start line's words for a mode; empty for the default, meta.
        public static string Describe(DealMode mode)
        {
            switch (mode)
            {
                case DealMode.UltraMeta:
                    return "; deal ultra-meta: Tier 1, High Tier 2 and Tournament decks, faction-balanced";
                case DealMode.MetaVariants:
                    return "; deal meta-variants: meta, netdeck and variant decks, faction-balanced";
                case DealMode.OffMeta:
                    return "; deal off-meta: netdeck and meme decks, faction-balanced";
                case DealMode.All:
                    return "; deal all: any roster deck, a faction drawn evenly";
                case DealMode.Mirror:
                    return "; deal mirror: the AI plays your own deck";
                default:
                    return "";
            }
        }

        // Faction-balanced draw over decks of these factions (one entry per deck,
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
