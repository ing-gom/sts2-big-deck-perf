using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace Sts2BigDeckPerf.Patches;

/// <summary>
/// Removes the per-action stutter that remains DURING combat with a very large deck (thousands of
/// Clone cards). Two engine handlers do work proportional to the whole draw pile on every common
/// action, so each draw / enemy death scans tens of thousands of cards:
///
///   1. <see cref="PlayerCombatState.RecalculateCardValues"/> iterates <c>AllCards</c> (every pile,
///      incl. the huge draw pile) and is invoked on EVERY coalesced combat-state change — i.e. on
///      every draw, power tick and enemy death. (This is the main "enemy dies → stutter" cost.)
///   2. <see cref="NetCombatCardDb.OnPileContentsChanged"/> re-scans the ENTIRE pile to assign net
///      ids whenever a pile's contents change. A normal draw removes one card from the draw pile,
///      firing this on a multi-thousand-card pile though no new card needs an id. (Draw stutter.)
///
/// Both are gated on a large pile so normal-size decks run the unchanged vanilla path.
/// </summary>
internal static class InCombatDeckPerf
{
    // Only divert when the draw pile is this big — below it the vanilla full scans are trivial.
    private const int LargeDrawPile = 400;

    // The reshuffle animates one NCard node per card into the draw pile; skip those visuals once the
    // deck is big enough that the deal becomes a frame-drop. Lower than LargeDrawPile because the
    // discard (≈ whole deck at reshuffle time) is what gets animated, and it hurts well before 400.
    private const int LargeDeckForShuffle = 150;

    /// <summary>
    /// For huge decks, recalc enchantment values only for the bounded, player-visible piles (hand,
    /// discard, exhaust, play) and skip the massive draw pile. Draw-pile cards aren't displayed and
    /// are recalculated as soon as they enter the hand (the next state-change includes the hand),
    /// so the visible result is identical — we just stop recomputing tens of thousands of unseen,
    /// unchanged cards on every single combat event.
    /// </summary>
    [HarmonyPatch(typeof(PlayerCombatState), "RecalculateCardValues")]
    internal static class RecalculateCardValuesPatch
    {
        private static bool Prefix(PlayerCombatState __instance)
        {
            if (__instance.DrawPile.Cards.Count < LargeDrawPile)
                return true; // small draw pile: vanilla recalcs everything (cheap).

            RecalcPile(__instance.Hand);
            RecalcPile(__instance.DiscardPile);
            RecalcPile(__instance.ExhaustPile);
            RecalcPile(__instance.PlayPile);
            return false;
        }

        private static void RecalcPile(CardPile pile)
        {
            foreach (var card in pile.Cards)
                card.Enchantment?.RecalculateValues();
        }
    }

    /// <summary>
    /// Skip the redundant O(N) net-id re-scan when the draw pile is huge. Every draw-pile card is
    /// already id'd (combat-start populate id's them; cards added by effects get id'd the moment
    /// they reach the hand/play pile, whose scans are never skipped). A normal draw only REMOVES a
    /// card from the draw pile, so re-scanning thousands of cards finds nothing new.
    /// </summary>
    [HarmonyPatch(typeof(NetCombatCardDb), "OnPileContentsChanged")]
    internal static class OnPileContentsChangedPatch
    {
        private static bool Prefix(CardPile pile)
        {
            if (pile.Type == PileType.Draw && pile.Cards.Count >= LargeDrawPile)
                return false; // huge draw pile: cards are pre-id'd; skip the wasteful full scan.
            return true;
        }
    }

    /// <summary>
    /// The reshuffle (draw pile empties mid-draw → discard is shuffled back in) re-adds every
    /// discard card to the draw pile through the FULL visual pipeline
    /// (<c>CardPileCmd.Shuffle</c> → <c>await Add(card, drawPile)</c>), instantiating an NCard node +
    /// fly tween per card. With a large deck that is hundreds–thousands of node instantiations in the
    /// middle of a draw — the "cards being dealt into the draw pile" frame drop the user sees.
    ///
    /// All Add overloads funnel into the (IEnumerable&lt;CardModel&gt;, CardPile, …) one; for a large
    /// deck we force <c>skipVisuals</c> on draw-pile adds. The cards still move (model + hooks + net
    /// id all run); only the per-card visual node/animation is skipped. The draw pile is just a count
    /// widget, so nothing visible is lost — the deal simply becomes instant instead of a stutter.
    /// </summary>
    [HarmonyPatch(typeof(CardPileCmd), nameof(CardPileCmd.Add),
        new[] { typeof(IEnumerable<CardModel>), typeof(CardPile), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool) })]
    internal static class AddToDrawPileSkipVisualsPatch
    {
        private static void Prefix(IEnumerable<CardModel> cards, CardPile newPile, ref bool skipVisuals)
        {
            if (skipVisuals || newPile.Type != PileType.Draw)
                return;

            var first = cards.FirstOrDefault();
            if (first?.Owner != null && first.Owner.Deck.Cards.Count >= LargeDeckForShuffle)
                skipVisuals = true;
        }
    }

    /// <summary>
    /// <see cref="PlayerCombatState.EndOfTurnCleanup"/> iterates <c>AllCards</c> at the end of every
    /// turn to clear single-turn flags. Those flags (one-turn retain/sly, temporary energy/star
    /// costs, exhaust-on-next-play) are only ever set on cards that were in hand this turn — draw-pile
    /// cards never carry them. So for huge decks we run the cleanup over the bounded visible piles
    /// only and skip the massive draw pile (identical result, no per-turn O(N) scan).
    /// </summary>
    [HarmonyPatch(typeof(PlayerCombatState), "EndOfTurnCleanup")]
    internal static class EndOfTurnCleanupPatch
    {
        private static bool Prefix(PlayerCombatState __instance)
        {
            if (__instance.DrawPile.Cards.Count < LargeDrawPile)
                return true;

            CleanPile(__instance.Hand);
            CleanPile(__instance.DiscardPile);
            CleanPile(__instance.ExhaustPile);
            CleanPile(__instance.PlayPile);
            return false;
        }

        private static void CleanPile(CardPile pile)
        {
            foreach (var card in pile.Cards)
                card.EndOfTurnCleanup();
        }
    }

    /// <summary>
    /// <see cref="CardPile.Clear"/> removes cards one-by-one via <c>RemoveInternal</c>, each an O(N)
    /// <c>Cards.Contains</c> + <c>List.Remove</c> — so clearing the (clone-bloated) draw pile is
    /// O(N²). Clear is only called at combat end (every pile) and run end (master deck), so the LAST
    /// enemy kill ending a combat triggers an O(N²) freeze — the "enemy dies → stutter". For a huge
    /// pile we clear the backing list in one shot (O(N)), still unsubscribing combat cards from the
    /// state tracker and clearing the pile-lookup cache; only the per-card teardown events (which the
    /// UI is about to discard anyway) are skipped.
    /// </summary>
    [HarmonyPatch(typeof(CardPile), nameof(CardPile.Clear))]
    internal static class ClearPatch
    {
        private static bool Prefix(CardPile __instance)
        {
            if (__instance.Cards.Count < LargeDrawPile)
                return true;

            bool isCombat = __instance.IsCombatPile;
            foreach (var card in __instance._cards)
            {
                if (isCombat)
                    CombatManager.Instance.StateTracker.Unsubscribe(card);
                PileLookupCache.Map.Remove(card);
            }
            __instance._cards.Clear();
            return false;
        }
    }
}
