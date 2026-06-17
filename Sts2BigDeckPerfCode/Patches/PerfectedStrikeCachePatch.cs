using System;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;

namespace Sts2BigDeckPerf.Patches;

/// <summary>
/// Fixes the per-draw stutter caused by cloning <c>PERFECTED_STRIKE</c> thousands of times.
///
/// Perfected Strike's damage multiplier is, verbatim (PerfectedStrike.cs):
/// <code>card.Owner.PlayerCombatState.AllCards.Count(c =&gt; c.Tags.Contains(CardTag.Strike))</code>
/// — an O(N) scan of EVERY card in EVERY pile. <see cref="CalculatedVar.Calculate"/> runs it every
/// time the card's value is computed, and <c>NCard.UpdateVisuals</c> computes the value every time the
/// card is drawn/rendered. With tens of thousands of (Strike-tagged) clones that is O(N) per draw —
/// the measured 60–170ms-per-card <c>UpdateVisuals</c> hitch.
///
/// We serve the Strike count from an O(1) cache. The Strike POPULATION of a combat only changes when
/// a card enters or leaves combat (which changes the total combat-pile card count); drawing/playing
/// merely moves cards between piles, leaving the total — and thus the Strike count — unchanged. So we
/// recompute only when the total card count changes, and otherwise return the cached value.
///
/// Gated to large decks and to Perfected Strike specifically (the one multiplier we know depends
/// solely on the Strike population), so all normal cards/play run the unchanged vanilla path.
/// </summary>
[HarmonyPatch(typeof(CalculatedVar), nameof(CalculatedVar.Calculate))]
internal static class PerfectedStrikeCachePatch
{
    private const int LargeDeck = 1000;
    private const string PerfectedStrikeId = "PERFECTED_STRIKE";

    private sealed class Counts { public int Strike = -1; public int Total = -1; }

    private static readonly ConditionalWeakTable<PlayerCombatState, Counts> Cache = new();

    private static bool Prefix(CalculatedVar __instance, Creature? target, ref decimal __result)
    {
        if (__instance._owner is not CardModel card)
            return true;
        Player? owner = card.Owner;
        if (owner == null || owner.Deck.Cards.Count < LargeDeck)
            return true; // normal-size deck: vanilla (the O(N) scan is cheap).
        if (!string.Equals(card.Id.Entry, PerfectedStrikeId, StringComparison.Ordinal))
            return true; // only Perfected Strike's Strike-counting multiplier is cached.

        // Mirror vanilla Calculate: multiplier is 0 outside combat, else the (cached) Strike count.
        decimal multiplier = 0m;
        if (CombatManager.Instance.IsInProgress && card.CombatState != null)
            multiplier = CachedStrikeCount(owner);

        // Perfected Strike uses CalculatedDamageVar, so GetBaseVar/GetExtraVar resolve to
        // DynamicVars.CalculationBase / DynamicVars.ExtraDamage (read directly — those protected
        // virtuals aren't publicized, and direct access avoids per-call reflection).
        __result = card.DynamicVars.CalculationBase.BaseValue
                 + card.DynamicVars.ExtraDamage.BaseValue * multiplier;
        return false;
    }

    // Exposed so the render throttle can include the Strike count (→ damage) in its signature.
    internal static int GetStrikeCount(Player owner) => CachedStrikeCount(owner);

    private static int CachedStrikeCount(Player owner)
    {
        PlayerCombatState pcs = owner.PlayerCombatState!;
        int total = pcs.Hand.Cards.Count + pcs.DrawPile.Cards.Count + pcs.DiscardPile.Cards.Count
                  + pcs.ExhaustPile.Cards.Count + pcs.PlayPile.Cards.Count;

        Counts entry = Cache.GetOrCreateValue(pcs);
        if (entry.Total != total)
        {
            entry.Strike = pcs.AllCards.Count(c => c.Tags.Contains(CardTag.Strike));
            entry.Total = total;
        }
        return entry.Strike;
    }
}
