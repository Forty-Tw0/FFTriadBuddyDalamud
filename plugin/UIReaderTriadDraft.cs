using FFXIVClientStructs.FFXIV.Component.GUI;
using MgAl2O4.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Draft rule card selection screen (PvP tournaments).
    ///
    /// AtkValues layout:
    ///   [0] uint (2?), [1] string "Draft"
    ///   15 cards, 5 values each starting at [3]: card image texture id (87000 + card id), stars, type, packed sides, not set
    ///   [77] string "Time Remaining: ..."
    /// Text node #3: tournament rules, e.g. "Draft/Plus" + line break + "Same"
    ///
    /// Card sets: set 1 & 2 offer 3 pairs (cards 0-5, 6-11), set 3 offers 3 single cards (12-14).
    /// Each option has a NineGrid frame node: set 1 = 14,15,16, set 2 = 28,29,30, set 3 = 42,43,44
    /// </summary>
    public class UIReaderTriadDraft : IUIReader
    {
        public const int NumSets = 3;
        public const int NumOptions = 3;

        private const int FirstCardValueIdx = 3;
        private const int ValuesPerCard = 5;
        private const int NumCards = 15;
        private const int CardTextureBase = 87000;

        private const uint RulesTextNodeId = 3;
        private static readonly uint[] optionFrameNodeIds = { 14, 15, 16, 28, 29, 30, 42, 43, 44 };

        public class State
        {
            // [set][option] => card ids, 2 for sets 0-1, 1 for set 2
            public int[][][] cardIds = new int[NumSets][][];
            public Vector2[][] optionPos = new Vector2[NumSets][];
            public Vector2[][] optionSize = new Vector2[NumSets][];
            public List<string> rules = new();

            public bool IsSameCards(State? other)
            {
                if (other == null || !rules.SequenceEqual(other.rules))
                {
                    return false;
                }

                for (int setIdx = 0; setIdx < NumSets; setIdx++)
                {
                    for (int optIdx = 0; optIdx < NumOptions; optIdx++)
                    {
                        var a = cardIds[setIdx][optIdx];
                        var b = other.cardIds[setIdx][optIdx];
                        if (a.Length != b.Length)
                        {
                            return false;
                        }

                        for (int idx = 0; idx < a.Length; idx++)
                        {
                            if (a[idx] != b[idx])
                            {
                                return false;
                            }
                        }
                    }
                }

                return true;
            }
        }

        public State? cachedState;
        public bool IsVisible { get; private set; }

        public Action<State?>? OnCardsChanged;

        public string GetAddonName()
        {
            return "TripleTriadPickUpDeckSelect";
        }

        public void OnAddonLost()
        {
            IsVisible = false;
            if (cachedState != null)
            {
                cachedState = null;
                OnCardsChanged?.Invoke(null);
            }
        }

        public void OnAddonShown(IntPtr addonPtr)
        {
            IsVisible = true;
        }

        public unsafe void OnAddonUpdate(IntPtr addonPtr)
        {
            var baseNode = (AtkUnitBase*)addonPtr;
            if (baseNode == null || baseNode->RootNode == null || !baseNode->RootNode->IsVisible())
            {
                return;
            }

            var newState = ReadState(baseNode);
            if (newState == null)
            {
                return;
            }

            bool cardsChanged = !newState.IsSameCards(cachedState);
            cachedState = newState;
            if (cardsChanged)
            {
                OnCardsChanged?.Invoke(newState);
            }
        }

        private unsafe State? ReadState(AtkUnitBase* baseNode)
        {
            if (baseNode->AtkValues == null || baseNode->AtkValuesCount < FirstCardValueIdx + (NumCards * ValuesPerCard))
            {
                return null;
            }

            var cardIds = new int[NumCards];
            for (int idx = 0; idx < NumCards; idx++)
            {
                int texId = baseNode->AtkValues[FirstCardValueIdx + (idx * ValuesPerCard)].Int;
                int cardId = texId - CardTextureBase;
                if (cardId <= 0 || cardId >= 1000)
                {
                    // not filled yet
                    return null;
                }

                cardIds[idx] = cardId;
            }

            var state = new State();
            state.rules = ParseRules(GUINodeUtils.GetNodeText(baseNode->GetNodeById(RulesTextNodeId)));

            for (int setIdx = 0; setIdx < NumSets; setIdx++)
            {
                state.cardIds[setIdx] = new int[NumOptions][];
                state.optionPos[setIdx] = new Vector2[NumOptions];
                state.optionSize[setIdx] = new Vector2[NumOptions];

                for (int optIdx = 0; optIdx < NumOptions; optIdx++)
                {
                    state.cardIds[setIdx][optIdx] = (setIdx < 2) ?
                        new[] { cardIds[(setIdx * 6) + (optIdx * 2)], cardIds[(setIdx * 6) + (optIdx * 2) + 1] } :
                        new[] { cardIds[12 + optIdx] };

                    var frameNode = baseNode->GetNodeById(optionFrameNodeIds[(setIdx * NumOptions) + optIdx]);
                    (state.optionPos[setIdx][optIdx], state.optionSize[setIdx][optIdx]) = GUINodeUtils.GetNodePosAndSize(frameNode);
                }
            }

            return state;
        }

        private static List<string> ParseRules(string? text)
        {
            // rules are separated by '/' and line breaks (SeString payload => control chars)
            if (string.IsNullOrEmpty(text))
            {
                return new List<string>();
            }

            var normalized = new string(text.Select(x => char.IsControl(x) ? '/' : x).ToArray());
            return normalized.Split('/')
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .ToList();
        }
    }
}
