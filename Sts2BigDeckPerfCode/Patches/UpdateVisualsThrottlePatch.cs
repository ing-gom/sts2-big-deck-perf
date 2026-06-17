using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2BigDeckPerf.Patches;

/// <summary>
/// Skips redundant <see cref="NCard.UpdateVisuals"/> re-renders of Perfected Strike on huge decks.
///
/// Even after the Strike-count multiplier is cached (so the value is O(1)), each render still pays
/// ~55ms for Godot's rich-text layout (<c>SetTextAutoSize</c>) of the card. The game re-renders hand
/// cards on every coalesced combat-state change, so a single drawn card re-renders several times with
/// IDENTICAL content — multiplying the cost.
///
/// We compute a cheap signature of everything that determines Perfected Strike's rendered face
/// (pile, preview mode, Strike count → damage, upgraded, energy cost, preview target) and skip the
/// re-render when it is unchanged from the last one. Gated to Perfected Strike on a large deck, so all
/// normal cards/play render exactly as vanilla.
///
/// Limitation: the signature does not include every damage modifier (e.g. a Strength change with no
/// other visible change), so in rare cases the shown damage could lag one trigger behind. Acceptable
/// for this extreme (tens-of-thousands-of-clones) case; revert this file if it ever misleads.
/// </summary>
[HarmonyPatch(typeof(NCard), nameof(NCard.UpdateVisuals))]
internal static class UpdateVisualsThrottlePatch
{
    private const int LargeDeck = 1000;
    private const string PerfectedStrikeId = "PERFECTED_STRIKE";

    private sealed class Sig { public string? Value; }

    private static readonly ConditionalWeakTable<NCard, Sig> LastSig = new();

    private static bool Prefix(NCard __instance, PileType pileType, CardPreviewMode previewMode)
    {
        var model = __instance.Model;
        if (model == null)
            return true;
        var owner = model.Owner;
        if (owner == null || owner.Deck.Cards.Count < LargeDeck)
            return true; // normal-size deck: always vanilla.
        if (model.Id.Entry != PerfectedStrikeId)
            return true; // only the known-slow card is throttled.

        int strike = PerfectedStrikeCachePatch.GetStrikeCount(owner);
        int energy = model.EnergyCost.GetWithModifiers(CostModifiers.All);
        var target = __instance._previewTarget ?? model.CurrentTarget;
        int targetHash = target?.GetHashCode() ?? 0;

        string sig = $"{(int)pileType}|{(int)previewMode}|{strike}|{(model.IsUpgraded ? 1 : 0)}|{energy}|{targetHash}";

        Sig last = LastSig.GetOrCreateValue(__instance);
        if (last.Value == sig)
            return false; // identical to the last render → skip the ~55ms rebuild.

        last.Value = sig;
        return true;
    }
}
