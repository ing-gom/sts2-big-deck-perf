using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace Sts2BigDeckPerf.Patches;

/// <summary>
/// Makes <see cref="CardModel.Pile"/> O(1) for very large decks.
///
/// Vanilla computes it every access:
/// <code>public CardPile? Pile => _owner?.Piles.FirstOrDefault(p => p.Cards.Contains(this));</code>
/// i.e. a linear <c>Contains</c> scan across every pile — including the (clone-bloated) draw pile
/// and master deck. With tens of thousands of cards each <c>card.Pile</c> read is O(N), and the
/// game reads it several times per draw / card move, so each action degrades to O(N) (and bulk
/// fills to O(N²)). This is the dominant per-draw stutter for huge Clone decks.
///
/// We keep a card→pile back-reference, maintained by the only two methods that change pile
/// membership (<see cref="CardPile.AddInternal"/> / <see cref="CardPile.RemoveInternal"/> —
/// MoveToTop/Bottom and the shuffle stay within one pile), and serve the getter from it.
///
/// Safety: the override is gated to large decks, so normal play runs the unchanged vanilla getter.
/// On a cache miss it also falls back to vanilla, so a miss is merely slow, never wrong.
/// </summary>
internal static class PileLookupCache
{
    // Only override the getter once a deck is this big; below it vanilla is already instant.
    private const int LargeDeck = 1000;

    // Card → the pile currently holding it. ConditionalWeakTable so finished-combat cards are GC'd.
    internal static readonly ConditionalWeakTable<CardModel, CardPile> Map = new();

    /// <summary>Record/refresh the card's pile after it is added to one.</summary>
    internal static void Track(CardModel card, CardPile pile) => Map.AddOrUpdate(card, pile);

    [HarmonyPatch(typeof(CardPile), nameof(CardPile.AddInternal))]
    internal static class AddInternalPatch
    {
        private static void Postfix(CardPile __instance, CardModel card) => Map.AddOrUpdate(card, __instance);
    }

    [HarmonyPatch(typeof(CardPile), nameof(CardPile.RemoveInternal))]
    internal static class RemoveInternalPatch
    {
        private static void Postfix(CardModel card) => Map.Remove(card);
    }

    [HarmonyPatch(typeof(CardModel), "Pile", MethodType.Getter)]
    internal static class PileGetterPatch
    {
        private static bool Prefix(CardModel __instance, ref CardPile? __result)
        {
            var owner = __instance.Owner;
            if (owner == null || owner.Deck.Cards.Count < LargeDeck)
                return true; // normal-size deck: unchanged vanilla getter.

            if (Map.TryGetValue(__instance, out var pile))
            {
                __result = pile;
                return false;
            }
            return true; // huge deck but card not tracked yet → vanilla fallback (correct, slow).
        }
    }
}
