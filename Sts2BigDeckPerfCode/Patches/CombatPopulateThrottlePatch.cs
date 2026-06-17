using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using Sts2BigDeckPerf.Localization;

namespace Sts2BigDeckPerf.Patches;

/// <summary>
/// Optimizes the per-combat deck build for very large decks (the long lag right before combat
/// begins, produced by Pael's Growth Clone decks that double every rest).
///
/// Vanilla <see cref="Player.PopulateCombatState"/> deep-clones EVERY deck card into the draw pile
/// in a single synchronous frame (<c>CombatManager.SetUpCombat</c>). With hundreds–thousands of
/// cards that is N <c>ClonePreservingMutability</c> calls in one frame: the game freezes before
/// the first turn renders.
///
/// Above <see cref="PopulateThreshold"/> we skip the vanilla synchronous populate and instead run
/// the identical work — clone each deck card into the draw pile, then shuffle — but time-sliced
/// across frames (with a progress bar), relocated into the async combat-start flow.
///
/// Correctness note: vanilla populates BEFORE <see cref="NetCombatCardDb.StartCombat"/> subscribes
/// to pile <c>ContentsChanged</c>, so it pays a single O(N) net-id pass. We populate AFTER that
/// subscription, so we add with <c>silent: true</c> (no per-card <c>ContentsChanged</c>, which would
/// otherwise re-scan the growing pile = O(N²)) and assign net ids ourselves via
/// <see cref="NetCombatCardDb.IdCardIfNecessary"/> — same end state, still O(N).
/// </summary>
internal static class CombatPopulateThrottle
{
    // Below this many deck cards the vanilla synchronous populate is instant — leave it alone so
    // normal play is completely untouched. Only oversized (clone-stacked) decks take the slow path.
    private const int PopulateThreshold = 200;

    // Same time-slice tuning as the rest-site clone throttle: keep each frame's clone burst short.
    private const double FrameBudgetMs = 6.0;
    private const int MinChunk = 16;
    private const int MaxChunk = 256;
    // Only show the progress bar when the populate is big enough to actually take time.
    private const int ProgressOverlayMin = 250;

    // Decks deferred by the PopulateCombatState prefix this SetUpCombat, consumed once by the
    // AfterCombatRoomLoaded prefix. One entry per player (multiplayer-safe).
    private static readonly List<(Player player, Rng rng, CombatState state)> _deferred = new();

    /// <summary>
    /// Skip the vanilla synchronous full-deck clone for oversized decks; record it for the
    /// time-sliced populate that runs from <see cref="AfterCombatRoomLoadedPatch"/>.
    /// </summary>
    [HarmonyPatch(typeof(Player), "PopulateCombatState")]
    internal static class PopulateCombatStatePatch
    {
        private static bool Prefix(Player __instance, Rng rng, CombatState state)
        {
            if (__instance.Deck.Cards.Count < PopulateThreshold)
                return true; // small deck: vanilla synchronous populate is instant.

            _deferred.Add((__instance, rng, state));
            return false; // skip vanilla; draw pile stays empty until the async populate runs.
        }
    }

    /// <summary>
    /// If any deck was deferred, run the time-sliced populate first, then hand off to the vanilla
    /// async combat start. Mirrors vanilla's CTS reset so <c>StartCombatInternal</c>'s cancellation
    /// token is fresh.
    /// </summary>
    [HarmonyPatch(typeof(CombatManager), "AfterCombatRoomLoaded")]
    internal static class AfterCombatRoomLoadedPatch
    {
        private static bool Prefix(CombatManager __instance)
        {
            if (_deferred.Count == 0)
                return true; // nothing oversized this combat: vanilla path.

            var pending = _deferred.ToList();
            _deferred.Clear();

            // Replicate the vanilla AfterCombatRoomLoaded CTS reset (public field on CombatManager).
            __instance._combatCts?.Cancel();
            __instance._combatCts?.Dispose();
            __instance._combatCts = new CancellationTokenSource();

            TaskHelper.RunSafely(PopulateThenStart(__instance, pending));
            return false;
        }
    }

    private static async Task PopulateThenStart(
        CombatManager mgr, List<(Player player, Rng rng, CombatState state)> pending)
    {
        foreach (var (player, rng, state) in pending)
            await ChunkedPopulate(player, rng, state);

        await mgr.StartCombatInternal();
    }

    // Time-sliced equivalent of Player.PopulateCombatState for one player.
    private static async Task ChunkedPopulate(Player player, Rng rng, CombatState state)
    {
        var deck = player.Deck.Cards.ToList();
        // PlayerCombatState is set by CombatManager.ResetCombatState before populate (same
        // assumption vanilla Player.PopulateCombatState makes).
        var drawPile = player.PlayerCombatState!.DrawPile;
        int total = deck.Count;
        var tree = Engine.GetMainLoop() as SceneTree;

        CanvasLayer? overlay = null;
        ProgressBar? bar = null;
        if (tree != null && total >= ProgressOverlayMin)
        {
            overlay = ProgressOverlay.Make(Strings.Get("preparing"), total, out bar);
            tree.Root.AddChild(overlay);
            // Yield once so the bar paints before the first heavy chunk.
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        try
        {
            var sw = new System.Diagnostics.Stopwatch();
            var chunk = new List<CardModel>(MaxChunk);
            int done = 0;
            while (done < total)
            {
                sw.Restart();
                chunk.Clear();
                while (done < total
                    && chunk.Count < MaxChunk
                    && (chunk.Count < MinChunk || sw.Elapsed.TotalMilliseconds < FrameBudgetMs))
                {
                    CardModel src = deck[done];
                    // state.CloneCard would call AddCard → card.CombatState → card.Pile, an O(N)
                    // all-piles scan, for EVERY clone → O(N²) populate (the real combat-entry cost).
                    // Replicate it directly: clone, then add to the combat-state card list, skipping
                    // the redundant CombatState validation (a fresh clone is never in another combat).
                    CardModel clone = (CardModel)src.ClonePreservingMutability();
                    state._allCards.Add(clone);
                    clone.DeckVersion = src;
                    chunk.Add(clone);
                    done++;
                }

                // Bulk add straight into the pile's backing list. Per-card AddInternal would run an
                // O(N) Cards.Contains check against the growing pile → O(N²) over the whole deck;
                // AddRange is O(chunk). We replicate AddInternal's only relevant side effects: assign
                // net ids (combat not in progress yet, so no StateTracker subscription, as vanilla)
                // and keep the pile-lookup cache in sync. silent ContentsChanged is intentionally
                // skipped (same as the prior silent: true add).
                drawPile._cards.AddRange(chunk);
                foreach (var clone in chunk)
                {
                    NetCombatCardDb.Instance.IdCardIfNecessary(clone);
                    PileLookupCache.Track(clone, drawPile);
                }

                if (bar != null && GodotObject.IsInstanceValid(bar)) bar.Value = done;

                if (tree != null && done < total)
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            // Match vanilla: shuffle the freshly populated draw pile.
            drawPile.RandomizeOrderInternal(player, rng, state);
        }
        finally
        {
            overlay?.QueueFree();
        }
    }
}
