using FFTriadBuddy;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Red deck for PvP matches with limits on pool cards. Each limit group has a mask of pool cards and number of slots,
    /// placing a pool card uses up one slot in every group containing it. Group with no slots left makes all its pool cards unavailable.
    ///
    /// - open tournament draft: one group per rarity, slots = star slots left in opponent's hand
    /// - own decks: 5 star group (max 1 per deck) and 4+ star group (max 2 per deck), minus cards already used
    ///
    /// Slot counts are packed in single int (3 bits per group) to keep copies cheap, simulation copies decks a lot.
    /// </summary>
    public class TriadDeckInstanceLimited : TriadDeckInstanceScreen
    {
        public const int MaxGroups = 8;
        private const int BitsPerGroup = 3;
        private const int SlotMask = (1 << BitsPerGroup) - 1;

        // [group] => mask of pool card indices, shared between copies (read only)
        private readonly int[] groupPoolMasks;
        private int packedSlots;

        public TriadDeckInstanceLimited(int[] groupPoolMasks, int[] groupSlots)
        {
            this.groupPoolMasks = groupPoolMasks;
            for (int idx = 0; idx < groupSlots.Length; idx++)
            {
                packedSlots |= (groupSlots[idx] & SlotMask) << (idx * BitsPerGroup);
            }
        }

        public TriadDeckInstanceLimited(TriadDeckInstanceLimited copyFrom) : base(copyFrom)
        {
            groupPoolMasks = copyFrom.groupPoolMasks;
            packedSlots = copyFrom.packedSlots;
        }

        /// <summary>
        /// Call after setting available cards: removes pool cards of groups that start with no slots
        /// </summary>
        public void ApplyLimits()
        {
            for (int groupIdx = 0; groupIdx < groupPoolMasks.Length; groupIdx++)
            {
                if (((packedSlots >> (groupIdx * BitsPerGroup)) & SlotMask) == 0)
                {
                    availableCardMask &= ~groupPoolMasks[groupIdx];
                }
            }
        }

        public override TriadDeckInstance CreateCopy()
        {
            return new TriadDeckInstanceLimited(this);
        }

        public override void OnCardPlacedFast(int cardIdx)
        {
            int cardMask = 1 << cardIdx;
            bool isPoolCard = (unknownPoolMask & cardMask) != 0;
            base.OnCardPlacedFast(cardIdx);

            if (!isPoolCard)
            {
                return;
            }

            for (int groupIdx = 0; groupIdx < groupPoolMasks.Length; groupIdx++)
            {
                if ((groupPoolMasks[groupIdx] & cardMask) != 0)
                {
                    int shift = groupIdx * BitsPerGroup;
                    int slots = (packedSlots >> shift) & SlotMask;
                    if (slots > 0)
                    {
                        slots--;
                        packedSlots = (packedSlots & ~(SlotMask << shift)) | (slots << shift);
                    }

                    if (slots == 0)
                    {
                        availableCardMask &= ~groupPoolMasks[groupIdx];
                    }
                }
            }
        }
    }
}
