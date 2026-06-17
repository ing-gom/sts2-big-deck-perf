# StS2 Big Deck Performance

A **Slay the Spire 2** mod that keeps **combat smooth on enormous decks** — the thousands-to-tens-of-thousands-of-cards decks you get from cloning a card with **Pael's Growth**.

[한국어 README](README.ko.md)

## The problem

The base game does several things by scanning the **entire deck** every time they happen. That's fine for a normal ~15–40 card deck, but on a deck of thousands it turns each combat action into an O(N) (or O(N²)) operation, so the game freezes:

- **Entering combat** clones every deck card into the draw pile one-by-one, each clone re-scanning all piles → O(N²) setup freeze.
- **`card.Pile`** (which pile a card is in) is recomputed by scanning every pile on every read — and it's read many times per draw.
- **Cards whose value scales with the deck** (e.g. **Perfected Strike**, "+damage for every Strike in your deck") recount the whole deck *every time the card is drawn/rendered*.
- The card visual is **re-rendered** several times per draw even when nothing changed.

## What this mod does

For large decks only (≈1,000+ cards), it makes those paths cheap:

- **O(1) pile lookup** — caches which pile each card is in instead of re-scanning.
- **Bulk combat setup** — builds the draw pile in one pass instead of card-by-card, with a top-screen progress bar.
- **Cached deck-scaling card values** — counts Strikes (etc.) once and reuses it while the deck is unchanged.
- **Skips redundant re-renders** of the same card.

Normal-size decks take the **completely unchanged** vanilla path.

## Does it change gameplay?

No. Card effects, RNG, damage values, and outcomes are identical — only the **performance** of huge decks is improved. `affects_gameplay` is `false`.

## Install

1. Build (or download a release) and place the `Sts2BigDeckPerf` folder in your STS2 `mods/` directory.
2. Enable it in the in-game mod menu.

Pairs well with **StS2 Clone Optimizer** (which optimizes the Pael's Growth *clone event* itself).

## License

MIT — see [LICENSE](LICENSE).
