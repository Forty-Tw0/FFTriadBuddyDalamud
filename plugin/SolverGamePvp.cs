using FFTriadBuddy;
using MgAl2O4.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Game solver input for PvP matches (personal build only, keep it out of official repo!)
    ///
    /// Plugin reads exact game state from memory, so unlike npc matches there's no need for TriadGameScreenMemory guesswork,
    /// solver state is built from scratch on every update: board, blue hand and visible red cards are known,
    /// hidden red cards are modeled by a pool of strong cards (red deck is unknown).
    ///
    /// Swap rule: card that disappeared from blue hand is in red hand now. It's identified at the start of match
    /// by comparing blue hand with player's decks (profile or learned from previous matches) and added to red deck as known card.
    ///
    /// Draft rule in open tournaments: both decks are drafted from the same star pattern (e.g. 1+2+3+4+5 stars).
    /// Every card red plays or shows removes its star slot, hidden red cards are modeled only by cards of remaining rarities.
    /// </summary>
    public class SolverGamePvp
    {
        public const int HandSize = 5;
        public const int MaxPoolSize = 10;                  // deck instance masks: 5 on hand + known + pool <= 15

        public TriadGameSolver gameSolver = new();
        public TriadDeckInstanceScreen? deckBlue;
        public TriadDeckInstanceScreen? deckRed;

        // PvP can put player on either side of game UI, solver state is mirrored so that player is always blue
        public bool isPlayerRed;
        private bool hasPlayerSide;

        // card taken from blue hand by swap rule, null = unknown or no swap
        public TriadCard? swappedLostCard;
        // card received from red by swap rule (red's own card, counts toward red's deck limits)
        private TriadCard? swappedReceivedCard;
        public int swappedBlueSlotIdx = -1;

        private bool hasCheckedMatchStart;
        private int lastNumOnBoard;
        private TriadCard?[]? learnedDeck;
        private TriadDeck? cachedThreatDeck;
        private readonly Dictionary<TriadCard, TriadDeck> cachedThreatDecksWithKnown = new();

        public Func<List<TriadCard[]>>? getProfileDecks;
        public Func<bool>? isOpenTournament;
        public Func<List<ETriadCardRarity>?>? getDraftScreenPattern;

        // draft: star pattern of both decks, cards placed by red in current match
        private List<ETriadCardRarity>? draftPattern;
        private readonly List<TriadCard> redPlayedCards = new();
        private readonly TriadCard?[] lastBoard = new TriadCard?[9];
        private readonly TriadCard?[] lastBlueHand = new TriadCard?[HandSize];
        private bool hasPlayedHistory;
        private readonly List<TriadCard> bluePlayedCards = new();
        private bool isBluePlayedKnown;
        // sudden death restart: both hands are a mix of both decks, deck limits don't apply
        private bool isMixedHands;
        private bool isRedPlayedValid;
        private readonly Dictionary<string, TriadDeck> cachedDraftDecks = new();
        private readonly Dictionary<string, TriadDeck> cachedFilteredDecks = new();

        /// <summary>
        /// Game UI was closed (or failed to read): look for start of a new match in next updates.
        /// Swap data and played cards are kept, UI reader can report transient errors mid match too.
        /// New match is detected by board cells getting emptied, see UpdateRedPlayed.
        /// </summary>
        public void OnGameClosed()
        {
            hasCheckedMatchStart = false;
            lastNumOnBoard = 0;
            hasPlayerSide = false;
            isPlayerRed = false;
        }

        private void ResetRedPlayed()
        {
            redPlayedCards.Clear();
            bluePlayedCards.Clear();
            Array.Clear(lastBoard);
            Array.Clear(lastBlueHand);
            hasPlayedHistory = false;
            isRedPlayedValid = false;
        }

        /// <summary>
        /// Track cards placed by red. Board colors can't be used for that (cards get flipped), instead track blue:
        /// red's cards = cards on board minus cards placed by blue.
        ///
        /// Blue placed cards are collected from blue hand slots getting emptied. Without history (plugin loaded mid match)
        /// they are found from number of empty hand slots, or by matching blue hand with player's decks.
        /// Card in flight (hand slot already empty, not on board yet) is simply not found on board, no harm done.
        /// </summary>
        private void UpdateRedPlayed(ScannerTriad.GameState screenOb)
        {
            // card removed or replaced on board = new match (or sudden death restart), start over
            for (int idx = 0; idx < lastBoard.Length; idx++)
            {
                if (lastBoard[idx] != null && screenOb.board[idx] != lastBoard[idx])
                {
                    ResetRedPlayed();
                    break;
                }
            }

            var boardCards = screenOb.board.Where(x => x != null).Select(x => x!).ToList();
            if (!hasPlayedHistory)
            {
                var inferred = InferBluePlayed(screenOb, boardCards);
                isBluePlayedKnown = inferred != null;
                bluePlayedCards.Clear();
                if (inferred != null)
                {
                    bluePlayedCards.AddRange(inferred);
                }
            }
            else
            {
                for (int idx = 0; idx < HandSize; idx++)
                {
                    if (lastBlueHand[idx] != null && screenOb.blueDeck[idx] == null)
                    {
                        bluePlayedCards.Add(lastBlueHand[idx]!);
                    }
                }
            }

            Array.Copy(screenOb.board, lastBoard, lastBoard.Length);
            Array.Copy(screenOb.blueDeck, lastBlueHand, HandSize);
            hasPlayedHistory = true;

            redPlayedCards.Clear();
            isRedPlayedValid = isBluePlayedKnown;
            if (isBluePlayedKnown)
            {
                redPlayedCards.AddRange(boardCards);
                foreach (var cardOb in bluePlayedCards)
                {
                    redPlayedCards.Remove(cardOb);
                }

                int numRedPlaced = screenOb.redDeck.Count(x => x == null);
                if (redPlayedCards.Count > numRedPlaced)
                {
                    Logger.WriteLine("PvP: red cards on board don't add up (found:{0}, placed:{1})", redPlayedCards.Count, numRedPlaced);
                    isRedPlayedValid = false;
                }
            }
        }

        private List<TriadCard>? InferBluePlayed(ScannerTriad.GameState screenOb, List<TriadCard> boardCards)
        {
            int numBluePlaced = screenOb.blueDeck.Count(x => x == null);
            int numRedPlaced = screenOb.redDeck.Count(x => x == null);
            if (numBluePlaced == 0)
            {
                return new List<TriadCard>();
            }

            if (numRedPlaced == 0 && numBluePlaced == boardCards.Count)
            {
                return new List<TriadCard>(boardCards);
            }

            // blue placed cards = player's deck minus cards still on hand, all matching decks need to agree
            var handCards = screenOb.blueDeck.Where(x => x != null).Select(x => x!).ToList();
            var referenceDecks = new List<TriadCard?[]>();
            if (learnedDeck != null)
            {
                referenceDecks.Add(learnedDeck);
            }

            var profileDecks = getProfileDecks?.Invoke();
            if (profileDecks != null)
            {
                referenceDecks.AddRange(profileDecks);
            }

            List<TriadCard>? result = null;
            foreach (var deck in referenceDecks)
            {
                var bluePlaced = deck.Where(x => x != null).Select(x => x!).ToList();
                if (bluePlaced.Count != HandSize || !handCards.All(x => bluePlaced.Remove(x)) || bluePlaced.Count != numBluePlaced)
                {
                    continue;
                }

                if (result != null && !result.OrderBy(x => x.Id).SequenceEqual(bluePlaced.OrderBy(x => x.Id)))
                {
                    Logger.WriteLine("PvP: can't tell blue cards on board, decks don't agree");
                    return null;
                }

                result = bluePlaced;
            }

            if (result == null)
            {
                Logger.WriteLine("PvP: can't tell blue cards on board, no matching deck");
            }

            return result;
        }

        /// <summary>
        /// Find which side of game UI belongs to player, call before converting UI state to solver input.
        /// Player's hand is never hidden, opponent's hand has hidden cards unless open rules show them.
        /// When both hands are fully visible from the start, use owned cards and player's decks instead.
        /// Decision sticks until game UI is closed, or until hidden cards point to the other side.
        /// </summary>
        public bool UpdatePlayerSide(UIStateTriadGame stateOb)
        {
            int numHiddenBlue = stateOb.blueDeck.Count(x => x != null && x.IsHidden);
            int numHiddenRed = stateOb.redDeck.Count(x => x != null && x.IsHidden);

            if (numHiddenBlue == 0 && numHiddenRed > 0)
            {
                SetPlayerSide(false, "hidden red cards");
            }
            else if (numHiddenRed == 0 && numHiddenBlue > 0)
            {
                SetPlayerSide(true, "hidden blue cards");
            }
            else if (!hasPlayerSide)
            {
                var parseCtx = new GameUIParser();
                int scoreBlue = GetPlayerHandScore(stateOb.blueDeck, parseCtx);
                int scoreRed = GetPlayerHandScore(stateOb.redDeck, parseCtx);
                if (scoreBlue != scoreRed)
                {
                    SetPlayerSide(scoreRed > scoreBlue, $"hand score blue:{scoreBlue} red:{scoreRed}");
                }
            }

            return isPlayerRed;
        }

        private void SetPlayerSide(bool isRed, string reason)
        {
            if (!hasPlayerSide || isPlayerRed != isRed)
            {
                Logger.WriteLine("PvP player side: {0} ({1})", isRed ? "red" : "blue", reason);
            }

            hasPlayerSide = true;
            isPlayerRed = isRed;
        }

        private int GetPlayerHandScore(UIStateTriadCard[] hand, GameUIParser parseCtx)
        {
            var cards = hand.Select(x => (x != null && x.isPresent && !x.IsHidden) ? x.ToTriadCard(parseCtx) : null).ToArray();
            var ownedCards = PlayerSettingsDB.Get().ownedCards;

            // owned cards: weak signal, opponent can own same cards
            int score = cards.Count(x => x != null && ownedCards.Contains(x));

            // matching player's deck on 4+ slots (swap rule can change one): strong signal
            var referenceDecks = new List<TriadCard?[]>();
            if (learnedDeck != null)
            {
                referenceDecks.Add(learnedDeck);
            }

            var profileDecks = getProfileDecks?.Invoke();
            if (profileDecks != null)
            {
                referenceDecks.AddRange(profileDecks);
            }

            foreach (var deckCards in referenceDecks)
            {
                int numMatching = 0;
                for (int idx = 0; idx < HandSize && idx < cards.Length && idx < deckCards.Length; idx++)
                {
                    numMatching += (cards[idx] != null && cards[idx] == deckCards[idx]) ? 1 : 0;
                }

                if (numMatching >= HandSize - 1)
                {
                    score += 10;
                    break;
                }
            }

            return score;
        }

        /// <summary>
        /// Call on every game update, returns null when there's nothing to solve
        /// </summary>
        public TriadGameSimulationState? UpdateGameState(ScannerTriad.GameState screenOb)
        {
            UpdateMatchStart(screenOb);

            if (screenOb.turnState != ScannerTriad.ETurnState.Active)
            {
                return null;
            }

            UpdateModifiers(screenOb.mods);

            int hiddenCardId = TriadCardDB.Get().hiddenCard.Id;
            var gameState = new TriadGameSimulationState
            {
                state = ETriadGameState.InProgressBlue,
                numCardsPlaced = 0,
            };

            for (int idx = 0; idx < gameState.board.Length; idx++)
            {
                var cardOb = screenOb.board[idx];
                if (cardOb != null)
                {
                    gameState.board[idx] = new TriadCardInstance(cardOb, screenOb.boardOwner[idx]);
                    gameState.numCardsPlaced++;
                }
            }

            // blue: everything is visible
            deckBlue = new TriadDeckInstanceScreen();
            deckBlue.UpdateAvailableCards(screenOb.blueDeck!);

            // red: visible cards + (swapped blue card) + pool for hidden ones
            int numHidden = 0;
            for (int idx = 0; idx < HandSize; idx++)
            {
                numHidden += (screenOb.redDeck[idx] != null && screenOb.redDeck[idx]!.Id == hiddenCardId) ? 1 : 0;
            }

            bool isLostCardHidden = (swappedLostCard != null) && (numHidden > 0) &&
                !screenOb.redDeck.Contains(swappedLostCard) &&
                !screenOb.blueDeck.Contains(swappedLostCard) &&
                !screenOb.board.Contains(swappedLostCard);

            TriadDeckInstanceLimited? limitedDeckRed = null;
            var redDeckOb = GetDraftThreatDeck(screenOb, hiddenCardId, out var draftSlots);
            if (redDeckOb != null && draftSlots != null)
            {
                limitedDeckRed = CreateDraftDeckInstance(redDeckOb, draftSlots);
            }
            else
            {
                bool hasDeckRules = !isMixedHands && !screenOb.mods.Exists(x => x is TriadGameModifierDraft || x is TriadGameModifierRandom);
                redDeckOb = GetFilteredThreatDeck(screenOb, hiddenCardId, isLostCardHidden ? swappedLostCard : null, hasDeckRules, out limitedDeckRed);
            }
            deckRed = limitedDeckRed ?? new TriadDeckInstanceScreen { deck = redDeckOb };
            deckRed.UpdateAvailableCards(screenOb.redDeck!);

            int numKnown = redDeckOb.knownCards.Count;
            if (numKnown > 0)
            {
                deckRed.availableCardMask |= 1 << HandSize;
            }

            // pool can be used only as many times as there are hidden cards left (minus known one)
            int poolBudget = Math.Max(0, numHidden - numKnown);
            int maxUnknownToUse = HandSize - numKnown;
            if (poolBudget > 0)
            {
                for (int idx = 0; idx < redDeckOb.unknownCardPool.Count; idx++)
                {
                    int cardMask = 1 << (HandSize + numKnown + idx);
                    deckRed.availableCardMask |= cardMask;
                    deckRed.unknownPoolMask |= cardMask;
                }
            }
            deckRed.numUnknownPlaced = Math.Max(0, maxUnknownToUse - poolBudget);
            limitedDeckRed?.ApplyLimits();

            gameState.deckBlue = deckBlue;
            gameState.deckRed = deckRed;
            gameState.forcedCardIdx = (screenOb.forcedBlueCard != null) ? deckBlue.GetCardIndex(screenOb.forcedBlueCard) : -1;

            foreach (var mod in gameSolver.simulation.modifiers)
            {
                mod.OnScreenUpdate(gameState);
            }

            return gameState;
        }

        private void UpdateModifiers(List<TriadGameModifier> screenMods)
        {
            // same setup as TriadGameScreenMemory: no special rules (they apply only to match start), just features
            var simMods = gameSolver.simulation.modifiers;
            bool hasChanges = (simMods.Count != screenMods.Count) || !simMods.All(screenMods.Contains);
            if (hasChanges)
            {
                simMods.Clear();
                simMods.AddRange(screenMods);
                gameSolver.simulation.specialRules = ETriadGameSpecialMod.None;
                gameSolver.simulation.modFeatures = TriadGameModifier.EFeature.None;
                foreach (var mod in simMods)
                {
                    gameSolver.simulation.modFeatures |= mod.GetFeatures();
                }
            }
        }

        #region match start: swap detection

        private void UpdateMatchStart(ScannerTriad.GameState screenOb)
        {
            int numOnBoard = screenOb.board.Count(x => x != null);

            // board was cleared = next match, unless it's sudden death restart (no new swap there, hand is a mix of both decks)
            // with sudden death rule rely on game UI closing between matches
            bool hasSuddenDeath = screenOb.mods.Exists(x => x is TriadGameModifierSuddenDeath);
            if (numOnBoard <= 1 && lastNumOnBoard > 1 && !hasSuddenDeath)
            {
                hasCheckedMatchStart = false;
                swappedLostCard = null;
                swappedReceivedCard = null;
                swappedBlueSlotIdx = -1;
                isMixedHands = false;
                ResetRedPlayed();
            }
            else if (numOnBoard <= 1 && lastNumOnBoard > 1)
            {
                // sudden death restart: hands are a mix of both decks, star slots and deck limits can't be tracked anymore
                draftPattern = null;
                isMixedHands = true;
                ResetRedPlayed();
            }
            lastNumOnBoard = numOnBoard;
            UpdateRedPlayed(screenOb);

            if (hasCheckedMatchStart)
            {
                return;
            }

            bool hasFullHand = screenOb.blueDeck.All(x => x != null);
            if (numOnBoard > 1 || !hasFullHand)
            {
                if (numOnBoard <= 1)
                {
                    // new match, but blue already placed a card: too late for swap detection
                    swappedLostCard = null;
                    swappedReceivedCard = null;
                    swappedBlueSlotIdx = -1;
                }

                // mid match (plugin loaded or UI reader recovered from errors): keep whatever is known
                hasCheckedMatchStart = numOnBoard > 1;
                return;
            }

            hasCheckedMatchStart = true;
            isMixedHands = false;
            swappedLostCard = null;
            swappedReceivedCard = null;
            swappedBlueSlotIdx = -1;

            var handCards = screenOb.blueDeck.Select(x => x!).ToArray();
            bool hasSwapRule = screenOb.mods.Exists(x => x is TriadGameModifierSwap);
            bool hasOwnDeck = !screenOb.mods.Exists(x => x is TriadGameModifierDraft || x is TriadGameModifierRandom);

            draftPattern = null;
            bool hasDraftRule = screenOb.mods.Exists(x => x is TriadGameModifierDraft);
            if (hasDraftRule && (isOpenTournament?.Invoke() ?? false))
            {
                // hand = drafted deck, unless swap took one card (then use pattern from draft screen)
                draftPattern = hasSwapRule ? getDraftScreenPattern?.Invoke() : handCards.Select(x => x.Rarity).ToList();
                Logger.WriteLine("PvP match start: open tournament draft, star pattern:{0}",
                    draftPattern != null ? string.Join("+", draftPattern.Select(x => (int)x + 1)) : "??");
            }

            if (!hasOwnDeck)
            {
                Logger.WriteLine("PvP match start: draft/random rule, hand is not player's deck");
                return;
            }

            if (!hasSwapRule)
            {
                LearnDeck(handCards, -1, null);
                return;
            }

            var referenceDecks = new List<TriadCard?[]>();
            if (learnedDeck != null)
            {
                referenceDecks.Add(learnedDeck);
            }

            var profileDecks = getProfileDecks?.Invoke();
            if (profileDecks != null)
            {
                referenceDecks.AddRange(profileDecks);
            }

            // 1. slot that received red card: the only card on hand that player doesn't own (decks can't use those)
            int swapSlotIdx = FindUnownedCardSlot(handCards);

            // 2. ...or the only slot that is different than reference decks (all of them need to agree)
            if (swapSlotIdx < 0)
            {
                var diffSlots = referenceDecks.Select(x => FindSingleDiffSlot(handCards, x)).Where(x => x >= 0).Distinct().ToList();
                swapSlotIdx = (diffSlots.Count == 1) ? diffSlots[0] : -1;
            }

            // 3. card from that slot: reference decks matching hand on every other slot (all of them need to agree)
            TriadCard? lostCard = null;
            if (swapSlotIdx >= 0)
            {
                var lostCards = referenceDecks.Select(x => FindLostCard(handCards, x, swapSlotIdx)).Where(x => x != null).Distinct().ToList();
                lostCard = (lostCards.Count == 1) ? lostCards[0] : null;
            }

            swappedBlueSlotIdx = swapSlotIdx;
            swappedReceivedCard = (swapSlotIdx >= 0) ? handCards[swapSlotIdx] : null;
            swappedLostCard = lostCard;

            Logger.WriteLine("PvP match start: swap blue[{0}]:{1}, lost:{2} (references:{3})",
                swapSlotIdx,
                swapSlotIdx >= 0 ? handCards[swapSlotIdx].Name.GetCodeName() : "??",
                lostCard != null ? lostCard.Name.GetCodeName() : "??",
                referenceDecks.Count);

            if (swapSlotIdx >= 0)
            {
                LearnDeck(handCards, swapSlotIdx, lostCard);
            }
        }

        private void LearnDeck(TriadCard[] handCards, int swapSlotIdx, TriadCard? lostCard)
        {
            // more than one slot changed = player switched to another deck, forget everything about old one
            int numChanged = 0;
            if (learnedDeck != null)
            {
                for (int idx = 0; idx < HandSize; idx++)
                {
                    numChanged += (idx != swapSlotIdx && learnedDeck[idx] != null && learnedDeck[idx] != handCards[idx]) ? 1 : 0;
                }
            }

            if (learnedDeck == null || numChanged > 1)
            {
                learnedDeck = new TriadCard?[HandSize];
            }

            for (int idx = 0; idx < HandSize; idx++)
            {
                if (idx != swapSlotIdx)
                {
                    learnedDeck[idx] = handCards[idx];
                }
                else if (lostCard != null)
                {
                    learnedDeck[idx] = lostCard;
                }
            }

            Logger.WriteLine("PvP learned deck: {0}", string.Join(", ", learnedDeck.Select(x => (x != null) ? x.Name.GetCodeName() : "??")));
        }

        private static int FindUnownedCardSlot(TriadCard[] handCards)
        {
            var ownedCards = PlayerSettingsDB.Get().ownedCards;
            if (ownedCards.Count == 0)
            {
                return -1;
            }

            int slotIdx = -1;
            int numUnowned = 0;
            for (int idx = 0; idx < handCards.Length; idx++)
            {
                if (!ownedCards.Contains(handCards[idx]))
                {
                    slotIdx = idx;
                    numUnowned++;
                }
            }

            return (numUnowned == 1) ? slotIdx : -1;
        }

        private static int FindSingleDiffSlot(TriadCard[] handCards, TriadCard?[] expectedCards)
        {
            if (expectedCards.Length != handCards.Length)
            {
                return -1;
            }

            int slotIdx = -1;
            int numDiffs = 0;
            for (int idx = 0; idx < handCards.Length; idx++)
            {
                if (expectedCards[idx] != null && handCards[idx] != expectedCards[idx])
                {
                    slotIdx = idx;
                    numDiffs++;
                }
            }

            // lost card still being on hand (in another slot) means cards were reordered, not swapped
            bool isValid = (numDiffs == 1) && (Array.IndexOf(handCards, expectedCards[slotIdx]) < 0);
            return isValid ? slotIdx : -1;
        }

        private static TriadCard? FindLostCard(TriadCard[] handCards, TriadCard?[] expectedCards, int swapSlotIdx)
        {
            if (expectedCards.Length != handCards.Length)
            {
                return null;
            }

            // reference deck must agree with hand on every other slot, otherwise it's not the deck being used
            // (empty slot in reference = not learned yet, ignore)
            for (int idx = 0; idx < handCards.Length; idx++)
            {
                if (idx != swapSlotIdx && expectedCards[idx] != null && handCards[idx] != expectedCards[idx])
                {
                    return null;
                }
            }

            var lostCard = expectedCards[swapSlotIdx];
            bool isValid = (lostCard != null) && (lostCard != handCards[swapSlotIdx]) && (Array.IndexOf(handCards, lostCard) < 0);
            return isValid ? lostCard : null;
        }

        #endregion

        #region opponent model

        /// <summary>
        /// Draft in open tournament: hidden red cards can only use star slots not taken by red cards played or visible on hand
        /// </summary>
        private TriadDeck? GetDraftThreatDeck(ScannerTriad.GameState screenOb, int hiddenCardId, out List<ETriadCardRarity>? remainingSlots)
        {
            remainingSlots = null;
            if (draftPattern == null || draftPattern.Count != HandSize)
            {
                return null;
            }

            var remaining = new List<ETriadCardRarity>(draftPattern);
            var usedCards = screenOb.redDeck.Where(x => x != null && x.Id != hiddenCardId).Select(x => x!);
            if (isRedPlayedValid)
            {
                usedCards = usedCards.Concat(redPlayedCards);
            }

            foreach (var cardOb in usedCards)
            {
                if (!remaining.Remove(cardOb.Rarity))
                {
                    // doesn't match pattern (swapped card?), don't trust it
                    Logger.WriteLine("PvP draft: card {0} doesn't fit star pattern, using generic opponent", cardOb.Name.GetCodeName());
                    draftPattern = null;
                    return null;
                }
            }

            if (remaining.Count == 0)
            {
                return null;
            }

            remaining.Sort();
            remainingSlots = remaining;
            var key = string.Join(",", remaining);
            if (!cachedDraftDecks.TryGetValue(key, out var deckOb))
            {
                deckOb = BuildDraftThreatDeck(TriadCardDB.Get().cards, remaining);
                cachedDraftDecks[key] = deckOb;
            }

            return deckOb;
        }

        /// <summary>
        /// Cards that red used or holds: visible on hand, played this match (if tracked), given to blue by swap
        /// </summary>
        private List<TriadCard> GetRedUsedCards(ScannerTriad.GameState screenOb, int hiddenCardId)
        {
            var result = screenOb.redDeck.Where(x => x != null && x.Id != hiddenCardId).Select(x => x!).ToList();
            if (isRedPlayedValid)
            {
                result.AddRange(redPlayedCards);
            }

            if (swappedReceivedCard != null)
            {
                result.Add(swappedReceivedCard);
            }

            return result.Distinct().ToList();
        }

        /// <summary>
        /// Generic PvP opponent, pool without cards red already used (no duplicates in deck).
        /// With own decks (no draft/random rules), deck limits apply too: max one 5 star and two 4+ star cards.
        /// Card taken from blue by swap doesn't count, it wasn't part of red's deck.
        /// </summary>
        private TriadDeck GetFilteredThreatDeck(ScannerTriad.GameState screenOb, int hiddenCardId, TriadCard? knownCard, bool hasDeckRules, out TriadDeckInstanceLimited? limitedDeck)
        {
            limitedDeck = null;

            var usedCards = GetRedUsedCards(screenOb, hiddenCardId);
            var limitCards = usedCards.Where(x => x != swappedLostCard).ToList();
            int slots5 = hasDeckRules ? Math.Max(0, 1 - limitCards.Count(x => x.Rarity == ETriadCardRarity.Legendary)) : HandSize;
            int slots4 = hasDeckRules ? Math.Max(0, 2 - limitCards.Count(x => x.Rarity >= ETriadCardRarity.Epic)) : HandSize;
            slots5 = Math.Min(slots5, slots4);

            if (usedCards.Count == 0)
            {
                // nothing known yet, limits are already part of generic pool
                return GetThreatDeck(knownCard);
            }

            var key = $"{knownCard?.Id ?? 0}|{slots5}|{slots4}|{string.Join(",", usedCards.Select(x => x.Id).OrderBy(x => x))}";
            if (!cachedFilteredDecks.TryGetValue(key, out var deckOb))
            {
                if (cachedFilteredDecks.Count > 200)
                {
                    cachedFilteredDecks.Clear();
                }

                // drop used cards and rarities that are not allowed anymore, so pool slots go to cards red can still have
                var candidates = TriadCardDB.Get().cards.Where(x => x != null && !usedCards.Contains(x) &&
                    (slots5 > 0 || x.Rarity != ETriadCardRarity.Legendary) &&
                    (slots4 > 0 || x.Rarity < ETriadCardRarity.Epic));

                deckOb = BuildThreatDeck(candidates, knownCard);
                cachedFilteredDecks[key] = deckOb;
            }

            if (hasDeckRules)
            {
                // group 0: 5 star pool cards, group 1: 4+ star pool cards
                var groupMasks = new int[2];
                int firstPoolIdx = HandSize + deckOb.knownCards.Count;
                for (int idx = 0; idx < deckOb.unknownCardPool.Count; idx++)
                {
                    var rarity = deckOb.unknownCardPool[idx].Rarity;
                    int cardMask = 1 << (firstPoolIdx + idx);
                    groupMasks[0] |= (rarity == ETriadCardRarity.Legendary) ? cardMask : 0;
                    groupMasks[1] |= (rarity >= ETriadCardRarity.Epic) ? cardMask : 0;
                }

                limitedDeck = new TriadDeckInstanceLimited(groupMasks, new[] { slots5, slots4 }) { deck = deckOb };
            }

            return deckOb;
        }

        /// <summary>
        /// Red deck instance limiting pool cards to star slots left (pool card bits start after hand, no known cards in draft deck)
        /// </summary>
        private static TriadDeckInstanceLimited CreateDraftDeckInstance(TriadDeck deckOb, List<ETriadCardRarity> remainingSlots)
        {
            int numRarities = (int)ETriadCardRarity.Legendary + 1;
            var rarityPoolMasks = new int[numRarities];
            var raritySlots = new int[numRarities];

            int firstPoolIdx = HandSize + deckOb.knownCards.Count;
            for (int idx = 0; idx < deckOb.unknownCardPool.Count; idx++)
            {
                rarityPoolMasks[(int)deckOb.unknownCardPool[idx].Rarity] |= 1 << (firstPoolIdx + idx);
            }

            foreach (var rarity in remainingSlots)
            {
                raritySlots[(int)rarity]++;
            }

            return new TriadDeckInstanceLimited(rarityPoolMasks, raritySlots) { deck = deckOb };
        }

        /// <summary>
        /// Pool split between remaining rarities (proportional to number of slots), strongest cards + best for each side
        /// </summary>
        public static TriadDeck BuildDraftThreatDeck(IEnumerable<TriadCard?> allCards, List<ETriadCardRarity> rarities)
        {
            var candidates = allCards.Where(x => x != null && x.IsValid() && x.Id > 0).Select(x => x!).ToList();
            var pool = new List<TriadCard>();

            var distinct = rarities.Distinct().ToList();
            for (int idx = 0; idx < distinct.Count; idx++)
            {
                int numSlots = rarities.Count(x => x == distinct[idx]);
                int budget = Math.Max(1, (MaxPoolSize * numSlots) / rarities.Count);
                budget = Math.Min(budget, MaxPoolSize - pool.Count - (distinct.Count - idx - 1));

                var rarityCards = candidates.Where(x => x.Rarity == distinct[idx]).ToList();
                int maxSize = pool.Count + budget;

                AddStrongest(pool, rarityCards, 1, maxSize);
                for (int sideIdx = 0; sideIdx < 4; sideIdx++)
                {
                    AddBestForSide(pool, rarityCards, sideIdx, maxSize);
                }
                AddStrongest(pool, rarityCards, maxSize - pool.Count, maxSize);
            }

            return new TriadDeck(new List<TriadCard>(), pool);
        }

        public TriadDeck GetThreatDeck(TriadCard? knownCard)
        {
            if (knownCard == null)
            {
                if (cachedThreatDeck == null || cachedThreatDeck.unknownCardPool.Count == 0)
                {
                    cachedThreatDeck = BuildThreatDeck(TriadCardDB.Get().cards, null);
                }

                return cachedThreatDeck;
            }

            if (!cachedThreatDecksWithKnown.TryGetValue(knownCard, out var deckOb) || deckOb.unknownCardPool.Count == 0)
            {
                deckOb = BuildThreatDeck(TriadCardDB.Get().cards, knownCard);
                cachedThreatDecksWithKnown[knownCard] = deckOb;
            }

            return deckOb;
        }

        /// <summary>
        /// Pool of strong cards covering highest numbers on every side, used in place of hidden red cards.
        /// Deck rules allow at most one 5 star and two 4+ star cards, so most of red hand will be 3 star or lower:
        /// - best card for each side (up to 3 star)
        /// - best card for each side (4 star)
        /// - best 5 star cards
        /// - fill rest with strongest remaining (up to 3 star)
        /// </summary>
        public static TriadDeck BuildThreatDeck(IEnumerable<TriadCard?> allCards, TriadCard? knownCard)
        {
            var candidates = allCards.Where(x => x != null && x.IsValid() && x.Id > 0 && x != knownCard).Select(x => x!).ToList();
            int maxPoolSize = (knownCard != null) ? (MaxPoolSize - 1) : MaxPoolSize;
            var pool = new List<TriadCard>();

            var commonCards = candidates.Where(x => x.Rarity <= ETriadCardRarity.Rare).ToList();
            var epicCards = candidates.Where(x => x.Rarity == ETriadCardRarity.Epic).ToList();
            var legendaryCards = candidates.Where(x => x.Rarity == ETriadCardRarity.Legendary).ToList();

            for (int sideIdx = 0; sideIdx < 4; sideIdx++)
            {
                AddBestForSide(pool, commonCards, sideIdx, maxPoolSize);
            }

            for (int sideIdx = 0; sideIdx < 4; sideIdx++)
            {
                AddBestForSide(pool, epicCards, sideIdx, maxPoolSize);
            }

            AddStrongest(pool, legendaryCards, 2, maxPoolSize);
            AddStrongest(pool, commonCards, maxPoolSize - pool.Count, maxPoolSize);

            var knownCards = new List<TriadCard>();
            if (knownCard != null)
            {
                knownCards.Add(knownCard);
            }

            return new TriadDeck(knownCards, pool);
        }

        private static int GetSum(TriadCard card) => card.Sides[0] + card.Sides[1] + card.Sides[2] + card.Sides[3];

        private static void AddBestForSide(List<TriadCard> pool, List<TriadCard> candidates, int sideIdx, int maxPoolSize)
        {
            if (pool.Count >= maxPoolSize)
            {
                return;
            }

            var bestCard = candidates
                .Where(x => !pool.Contains(x))
                .OrderByDescending(x => x.Sides[sideIdx])
                .ThenByDescending(GetSum)
                .ThenBy(x => x.Id)
                .FirstOrDefault();

            if (bestCard != null)
            {
                pool.Add(bestCard);
            }
        }

        private static void AddStrongest(List<TriadCard> pool, List<TriadCard> candidates, int numCards, int maxPoolSize)
        {
            numCards = Math.Min(numCards, maxPoolSize - pool.Count);
            if (numCards > 0)
            {
                pool.AddRange(candidates
                    .Where(x => !pool.Contains(x))
                    .OrderByDescending(GetSum)
                    .ThenBy(x => x.Id)
                    .Take(numCards));
            }
        }

        #endregion
    }
}
