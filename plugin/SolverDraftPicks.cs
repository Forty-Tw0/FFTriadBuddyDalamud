using FFTriadBuddy;
using MgAl2O4.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Draft pick suggestions: tests every combination of offered options (3 x 3 x 3 = 27 decks)
    /// with random play simulations (like deck optimizer).
    ///
    /// Every option in a set has the same star pattern, so all drafted decks share one rarity composition
    /// (e.g. 1+2+3+4+5 stars). Opponent is modeled by decks with the same composition, cards picked randomly
    /// from the strongest cards of each rarity. Same opponent decks are used for every combination to keep
    /// comparison fair. Open tournament rules change, they are read from draft screen and used in simulations.
    /// </summary>
    public class SolverDraftPicks
    {
        private const int NumGamesPerDeck = 1000;
        private const int NumOpponentDecks = 100;
        private const int NumCandidatesPerRarity = 10;

        // [set][option] => best win chance of any deck using this option, negative = not solved yet
        public float[][] optionScores = CreateScores();
        public int[] bestOptions = { -1, -1, -1 };
        public bool IsRunning { get; private set; }

        // star pattern of last seen draft screen, used by PvP match hints
        public List<ETriadCardRarity>? lastStarPattern;

        private int passId;

        private static float[][] CreateScores()
        {
            var scores = new float[UIReaderTriadDraft.NumSets][];
            for (int idx = 0; idx < scores.Length; idx++)
            {
                scores[idx] = new float[] { -1, -1, -1 };
            }

            return scores;
        }

        public void OnCardsChanged(UIReaderTriadDraft.State? state)
        {
            int myPassId = Interlocked.Increment(ref passId);
            optionScores = CreateScores();
            bestOptions = new[] { -1, -1, -1 };
            IsRunning = false;

            if (state == null)
            {
                return;
            }

            // resolve cards
            var cardDB = TriadCardDB.Get();
            var options = new TriadCard[UIReaderTriadDraft.NumSets][][];
            for (int setIdx = 0; setIdx < UIReaderTriadDraft.NumSets; setIdx++)
            {
                options[setIdx] = new TriadCard[UIReaderTriadDraft.NumOptions][];
                for (int optIdx = 0; optIdx < UIReaderTriadDraft.NumOptions; optIdx++)
                {
                    var ids = state.cardIds[setIdx][optIdx];
                    options[setIdx][optIdx] = new TriadCard[ids.Length];
                    for (int idx = 0; idx < ids.Length; idx++)
                    {
                        var cardOb = cardDB.FindById(ids[idx]);
                        if (cardOb == null || !cardOb.IsValid())
                        {
                            Logger.WriteLine("Draft: unknown card id:{0}", ids[idx]);
                            return;
                        }

                        options[setIdx][optIdx][idx] = cardOb;
                    }
                }
            }

            // star pattern is needed by PvP match hints even when draft hints are disabled
            lastStarPattern = options.SelectMany(x => x[0]).Select(x => x.Rarity).ToList();
            if (!Service.pluginConfig.ShowDraftPickHints)
            {
                return;
            }

            var rules = ParseRules(state.rules);

            IsRunning = true;
            Task.Run(() => SolveAll(myPassId, options, rules));
        }

        private static List<TriadGameModifier> ParseRules(List<string> ruleNames)
        {
            var parseCtx = new GameUIParser();
            var rules = new List<TriadGameModifier>();
            foreach (var name in ruleNames)
            {
                var ruleOb = parseCtx.ParseModifier(name, false);
                if (ruleOb == null)
                {
                    Logger.WriteLine("Draft: unknown rule '{0}', ignoring", name);
                }
                else if (!(ruleOb is TriadGameModifierNone) && !rules.Contains(ruleOb))
                {
                    rules.Add(ruleOb);
                }
            }

            Logger.WriteLine("Draft: rules [{0}]", string.Join(", ", rules.Select(x => x.GetCodeName())));
            return rules;
        }

        private void SolveAll(int myPassId, TriadCard[][][] options, List<TriadGameModifier> rules)
        {
            try
            {
                var opponentDecks = BuildOpponentDecks(options);
                var deckScores = new float[27];

                Parallel.For(0, 27, (comboIdx, loopState) =>
                {
                    if (myPassId != passId)
                    {
                        loopState.Stop();
                        return;
                    }

                    var cards = new List<TriadCard>();
                    cards.AddRange(options[0][comboIdx % 3]);
                    cards.AddRange(options[1][(comboIdx / 3) % 3]);
                    cards.AddRange(options[2][comboIdx / 9]);

                    deckScores[comboIdx] = GetWinChance(new TriadDeck(cards), opponentDecks, rules);
                });

                if (myPassId != passId)
                {
                    return;
                }

                var newScores = CreateScores();
                int bestCombo = 0;
                for (int comboIdx = 0; comboIdx < 27; comboIdx++)
                {
                    int[] opts = { comboIdx % 3, (comboIdx / 3) % 3, comboIdx / 9 };
                    for (int setIdx = 0; setIdx < 3; setIdx++)
                    {
                        newScores[setIdx][opts[setIdx]] = Math.Max(newScores[setIdx][opts[setIdx]], deckScores[comboIdx]);
                    }

                    if (deckScores[comboIdx] > deckScores[bestCombo])
                    {
                        bestCombo = comboIdx;
                    }
                }

                optionScores = newScores;
                bestOptions = new[] { bestCombo % 3, (bestCombo / 3) % 3, bestCombo / 9 };
                Logger.WriteLine("Draft: best options {0},{1},{2} => {3:P0}", bestOptions[0] + 1, bestOptions[1] + 1, bestOptions[2] + 1, deckScores[bestCombo]);
            }
            catch (Exception ex)
            {
                Service.logger.Error(ex, "Draft pick solver failed");
            }
            finally
            {
                if (myPassId == passId)
                {
                    IsRunning = false;
                }
            }
        }

        private static List<TriadDeck> BuildOpponentDecks(TriadCard[][][] options)
        {
            // all combinations share star pattern: use cards of first option in each set
            var rarities = new List<ETriadCardRarity>();
            for (int setIdx = 0; setIdx < options.Length; setIdx++)
            {
                foreach (var card in options[setIdx][0])
                {
                    rarities.Add(card.Rarity);
                }
            }

            for (int setIdx = 0; setIdx < options.Length; setIdx++)
            {
                for (int optIdx = 1; optIdx < options[setIdx].Length; optIdx++)
                {
                    var optRarities = options[setIdx][optIdx].Select(x => x.Rarity).OrderBy(x => x);
                    if (!optRarities.SequenceEqual(options[setIdx][0].Select(x => x.Rarity).OrderBy(x => x)))
                    {
                        Logger.WriteLine("Draft: set {0} options have different star patterns, using generic opponent", setIdx + 1);
                        return new List<TriadDeck>() { SolverGamePvp.BuildThreatDeck(TriadCardDB.Get().cards, null) };
                    }
                }
            }

            var candidates = new Dictionary<ETriadCardRarity, List<TriadCard>>();
            foreach (var rarity in rarities.Distinct())
            {
                candidates[rarity] = TriadCardDB.Get().cards
                    .Where(x => x != null && x.IsValid() && x.Id > 0 && x.Rarity == rarity)
                    .Select(x => x!)
                    .OrderByDescending(x => x.Sides[0] + x.Sides[1] + x.Sides[2] + x.Sides[3])
                    .ThenBy(x => x.Id)
                    .Take(NumCandidatesPerRarity)
                    .ToList();
            }

            // fixed seed: same opponents for every evaluated combination
            var rand = new Random(0);
            var decks = new List<TriadDeck>();
            for (int deckIdx = 0; deckIdx < NumOpponentDecks; deckIdx++)
            {
                var cards = new List<TriadCard>();
                foreach (var rarity in rarities)
                {
                    var list = candidates[rarity].Where(x => !cards.Contains(x)).ToList();
                    if (list.Count == 0)
                    {
                        break;
                    }

                    cards.Add(list[rand.Next(list.Count)]);
                }

                if (cards.Count == 5)
                {
                    decks.Add(new TriadDeck(cards));
                }
            }

            if (decks.Count == 0)
            {
                decks.Add(SolverGamePvp.BuildThreatDeck(TriadCardDB.Get().cards, null));
            }

            Logger.WriteLine("Draft: opponent star pattern {0}, {1} decks", string.Join("+", rarities.Select(x => (int)x + 1)), decks.Count);
            return decks;
        }

        private static float GetWinChance(TriadDeck deck, List<TriadDeck> opponentDecks, List<TriadGameModifier> rules)
        {
            var solver = new TriadGameSolver();
            solver.InitializeSimulation(rules);
            // same as PvP hints: special rules apply only to match start, keep just features
            // (draft's IgnoreOwnedCheck would stop every game after first blue move => 0%)
            solver.simulation.specialRules = ETriadGameSpecialMod.None;
            var agent = new TriadGameAgentRandom(solver, 0);

            // same scoring as deck optimizer: win = 2, draw = 1, half of games started by each side
            int score = 0;
            for (int idx = 0; idx < NumGamesPerDeck / 2; idx++)
            {
                var opponentDeck = opponentDecks[idx % opponentDecks.Count];
                var gameR = solver.StartSimulation(deck, opponentDeck, ETriadGameState.InProgressRed);
                solver.RunSimulation(gameR, agent, agent);
                score += (gameR.state == ETriadGameState.BlueWins) ? 2 : (gameR.state == ETriadGameState.BlueDraw) ? 1 : 0;

                var gameB = solver.StartSimulation(deck, opponentDeck, ETriadGameState.InProgressBlue);
                solver.RunSimulation(gameB, agent, agent);
                score += (gameB.state == ETriadGameState.BlueWins) ? 2 : (gameB.state == ETriadGameState.BlueDraw) ? 1 : 0;
            }

            return score / (2.0f * NumGamesPerDeck);
        }
    }
}
