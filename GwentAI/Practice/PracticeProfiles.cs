using System;
using System.Collections.Generic;
using System.Linq;
using GwentGameplay;
using GwentGameplay.AI;
using GwentUnity;
using GwentUnity.Vanity;
using GwentUnity.Vanity.Taunts;
using HarmonyLib;
using UnityEngine;

namespace GwentAI.Practice
{
    // Dresses the Practice opponent in the look Profiles draws. Everything
    // the client shows of the opponent (the intro panel, the board, the end
    // screen, the voice and bubble of its taunts) reads the AI seat's
    // PlayerInfo, so a new PlayerInfo set before the board is built changes
    // all of them. The search never copies PlayerInfo, so the AI's play is
    // the same with the look on and off.
    //
    // The ids come from the client's own vanity catalogue at runtime, never
    // from a table here: avatars that belong to single-player only or carry
    // no taunt pack are left out, so the opponent's taunts always have a
    // voice. A failure here is logged once a game and leaves the stock look.
    internal static class PracticeProfiles
    {
        private static Profiles.Catalog s_Catalog;

        // The AI seat's look for a new Practice, arena or casual game, after
        // the seat is set up and before the board is built; null when
        // GWENT_AI_PROFILES is off (unless force: a casual opponent always
        // looks like a player) or the look could not be applied.
        public static Profiles.Look Apply(GameController game, EPlayerId human, int seed, Action<string> log, bool force = false)
        {
            if (!Profiles.Enabled && !force)
            {
                return null;
            }
            try
            {
                Profiles.Catalog catalog = Catalog(log);
                if (catalog == null)
                {
                    return null;
                }
                EPlayerId ai = game.PlayerManager.GetOpponentPlayerId(human);
                Player seat = game.PlayerManager.GetPlayer(ai);
                PlayerInfo mine = game.PlayerManager.GetPlayer(human).Info;
                // Without a season the highest rank reads 0, yet no rank shows.
                RankedInfoHolder ranks = Singleton<RankedInfoHolder>.Instance;
                ProfileManager profile = Singleton<ProfileManager>.Instance;
                int maxRank = ranks == null || profile == null || profile.CurrentSeason == null ? -1 : ranks.GetMaxRankNumber();
                // A personality (GWENT_AI_PERSONALITY) wears its own look
                // style and any ids it sets; otherwise the persona's.
                Personality.Profile personality = Personality.Choose(Environment.GetEnvironmentVariable(Personality.Variable), seed);
                Profiles.Look look = Personality.Dress(
                    Profiles.Draw(seed, catalog, Personality.StyleFor(seed), mine?.Level ?? 1, mine?.Rank ?? -1, maxRank), personality?.Look);
                return Wear(game, ai, seat, look, log) ? look : null;
            }
            catch (Exception ex)
            {
                log("Practice AI profile failed (the stock look stays): " + ex);
                return null;
            }
        }

        // A rival's look (Rivals.Look): its handle, level and its own avatar,
        // border and title, whatever GWENT_AI_PROFILES says; null when the
        // look could not be applied (the stock look then stays).
        public static Profiles.Look Apply(GameController game, EPlayerId human, Rivals.Rival rival, Action<string> log)
        {
            try
            {
                Profiles.Catalog catalog = Catalog(log);
                if (catalog == null)
                {
                    return null;
                }
                EPlayerId ai = game.PlayerManager.GetOpponentPlayerId(human);
                Player seat = game.PlayerManager.GetPlayer(ai);
                PlayerInfo mine = game.PlayerManager.GetPlayer(human).Info;
                RankedInfoHolder ranks = Singleton<RankedInfoHolder>.Instance;
                ProfileManager profile = Singleton<ProfileManager>.Instance;
                int maxRank = ranks == null || profile == null || profile.CurrentSeason == null ? -1 : ranks.GetMaxRankNumber();
                Profiles.Look look = Rivals.Look(rival, catalog, mine?.Level ?? 1, mine?.Rank ?? -1, maxRank);
                return Wear(game, ai, seat, look, log) ? look : null;
            }
            catch (Exception ex)
            {
                log($"Practice AI profile for the rival {rival.Name} failed (the stock look stays): " + ex);
                return null;
            }
        }

        // Puts the look on the AI's seat; false when one of its ids is not in the client.
        private static bool Wear(GameController game, EPlayerId ai, Player seat, Profiles.Look look, Action<string> log)
        {
            VanityAssetsLoader vanity = VanityAssetsLoader.Instance;
            AvatarDefinition avatar = vanity.GetAvatar(look.AvatarId);
            if (avatar == null || vanity.GetBorder(look.BorderId) == null || vanity.GetTitle(look.TitleId) == null)
            {
                log($"Practice AI profile not applied: avatar {look.AvatarId}, border {look.BorderId} or title {look.TitleId} is not in the client");
                return false;
            }
            // A new object in both places: the settings come from a shared
            // asset, which must keep the stock look for a later game.
            PlayerInfo info = new PlayerInfo
            {
                Name = look.Name,
                // No free text: the client shows the title item (TitleId).
                Title = string.Empty,
                Level = look.Level,
                MMR = -1,
                Rank = look.Rank,
                Personality = seat.Info?.Personality ?? new PersonalityNameRef(),
                Vanity = new PlayerVanityData
                {
                    AvatarId = look.AvatarId,
                    TauntPackId = avatar.TauntPackId,
                    BorderId = look.BorderId,
                    TitleId = look.TitleId,
                    BoardId = 0,
                },
            };
            game.GameInstance.Settings.GetPlayerSettings(ai).Info = info;
            seat.Info = info;
            log($"Practice AI profile: {look.Name}, avatar {look.AvatarId}, border {look.BorderId}, title {look.TitleId}, level {look.Level}, rank {look.Rank}");
            return true;
        }

        // The catalogue, read once the client has loaded it.
        private static Profiles.Catalog Catalog(Action<string> log)
        {
            if (s_Catalog != null)
            {
                return s_Catalog;
            }
            VanityAssetsLoader vanity = VanityAssetsLoader.Instance;
            Dictionary<ulong, AvatarDefinition> avatars = Field<AvatarDefinition>(vanity, "m_Avatars");
            Dictionary<ulong, BorderDefinition> borders = Field<BorderDefinition>(vanity, "m_Borders");
            Dictionary<ulong, TitleDefinition> titles = Field<TitleDefinition>(vanity, "m_Titles");
            ulong[] voiced = avatars.Where(entry => entry.Value != null && !entry.Value.IsSinglePlayer && vanity.GetTauntPack(entry.Value.TauntPackId) != null)
                .Select(entry => entry.Key).ToArray();
            ulong[] showy = borders.Where(entry => entry.Value != null && Showy(entry.Value)).Select(entry => entry.Key).ToArray();
            if (voiced.Length == 0 || borders.Count == 0 || titles.Count == 0)
            {
                log($"Practice AI profile not applied: the client's vanity catalogue is not loaded ({voiced.Length} avatars, {borders.Count} borders, {titles.Count} titles)");
                return null;
            }
            s_Catalog = new Profiles.Catalog(voiced, borders.Keys, titles.Keys, showy, VanityAssetsLoader.DEFAULT_BORDER_ID, VanityAssetsLoader.DEFAULT_TITLE_ID);
            log($"Practice AI profiles: {voiced.Length} of {avatars.Count} avatars (single-player or voiceless left out), {borders.Count} borders ({showy.Length} showy), {titles.Count} titles");
            return s_Catalog;
        }

        private static Dictionary<ulong, T> Field<T>(VanityAssetsLoader vanity, string name)
        {
            return (Dictionary<ulong, T>)AccessTools.Field(typeof(VanityAssetsLoader), name).GetValue(vanity);
        }

        // A border that moves: its prefab animates or emits particles.
        private static bool Showy(BorderDefinition border)
        {
            CosmeticViewBorder prefab = border.BorderPrefab;
            return prefab != null
                && (prefab.GetComponentsInChildren<Animator>(true).Length > 0 || prefab.GetComponentsInChildren<ParticleSystem>(true).Length > 0);
        }
    }
}
