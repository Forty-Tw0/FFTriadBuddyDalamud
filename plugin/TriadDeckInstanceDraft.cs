using FFTriadBuddy;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Red deck for open tournament draft matches: pool cards are limited by star slots left in opponent's hand.
    /// Placing a pool card uses up one slot of its rarity, when there are none left all pool cards of that rarity
    /// become unavailable (e.g. with one 5 star slot left, simulation can't play two 5 star cards from pool).
    ///
    /// Slot counts are packed in single int (3 bits per rarity) to keep copies cheap, simulation copies decks a lot.
    /// </summary>
    public class TriadDeckInstanceDraft : TriadDeckInstanceScreen
    {
        private const int BitsPerRarity = 3;
        private const int RarityMask = (1 << BitsPerRarity) - 1;

        // [rarity] => mask of pool card indices with that rarity, shared between copies (read only)
        private readonly int[] rarityPoolMasks;
        private int packedSlots;

        public TriadDeckInstanceDraft(int[] rarityPoolMasks, int[] raritySlots)
        {
            this.rarityPoolMasks = rarityPoolMasks;
            for (int idx = 0; idx < raritySlots.Length; idx++)
            {
                packedSlots |= (raritySlots[idx] & RarityMask) << (idx * BitsPerRarity);
            }
        }

        public TriadDeckInstanceDraft(TriadDeckInstanceDraft copyFrom) : base(copyFrom)
        {
            rarityPoolMasks = copyFrom.rarityPoolMasks;
            packedSlots = copyFrom.packedSlots;
        }

        public override TriadDeckInstance CreateCopy()
        {
            return new TriadDeckInstanceDraft(this);
        }

        public override void OnCardPlacedFast(int cardIdx)
        {
            bool isPoolCard = (unknownPoolMask & (1 << cardIdx)) != 0;
            base.OnCardPlacedFast(cardIdx);

            if (isPoolCard)
            {
                for (int rarityIdx = 0; rarityIdx < rarityPoolMasks.Length; rarityIdx++)
                {
                    if ((rarityPoolMasks[rarityIdx] & (1 << cardIdx)) != 0)
                    {
                        int shift = rarityIdx * BitsPerRarity;
                        int slots = (packedSlots >> shift) & RarityMask;
                        if (slots > 0)
                        {
                            slots--;
                            packedSlots = (packedSlots & ~(RarityMask << shift)) | (slots << shift);
                        }

                        if (slots == 0)
                        {
                            availableCardMask &= ~rarityPoolMasks[rarityIdx];
                        }

                        break;
                    }
                }
            }
        }
    }
}
