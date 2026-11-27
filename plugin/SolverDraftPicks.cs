using FFTriadBuddy;
using MgAl2O4.Utils;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Draft pick suggestions: tests every combination of offered options (3 x 3 x 3 = 27 decks)
    /// against the same pool of strong cards used for PvP hints, with random play simulations (like deck optimizer).
    /// Tournament rules are not known on draft screen, decks are compared without extra rules.
    /// </summary>
    public class SolverDraftPicks
    {
        private const int NumGamesPerDeck = 1000;

        // [set][option] => best win chance of any deck using this option, negative = not solved yet
        public float[][] optionScores = CreateScores();
        public int[] bestOptions = { -1, -1, -1 };
        public bool IsRunning { get; private set; }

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

            if (state == null || !Service.pluginConfig.ShowDraftPickHints)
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

            IsRunning = true;
            Task.Run(() => SolveAll(myPassId, options));
        }

        private void SolveAll(int myPassId, TriadCard[][][] options)
        {
            try
            {
                var threatDeck = SolverGamePvp.BuildThreatDeck(TriadCardDB.Get().cards, null);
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

                    deckScores[comboIdx] = GetWinChance(new TriadDeck(cards), threatDeck, comboIdx);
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

        private static float GetWinChance(TriadDeck deck, TriadDeck threatDeck, int seed)
        {
            var solver = new TriadGameSolver();
            solver.InitializeSimulation(Array.Empty<TriadGameModifier>());
            var agent = new TriadGameAgentRandom(solver, seed);

            // same scoring as deck optimizer: win = 2, draw = 1, half of games started by each side
            int score = 0;
            for (int idx = 0; idx < NumGamesPerDeck / 2; idx++)
            {
                var gameR = solver.StartSimulation(deck, threatDeck, ETriadGameState.InProgressRed);
                solver.RunSimulation(gameR, agent, agent);
                score += (gameR.state == ETriadGameState.BlueWins) ? 2 : (gameR.state == ETriadGameState.BlueDraw) ? 1 : 0;

                var gameB = solver.StartSimulation(deck, threatDeck, ETriadGameState.InProgressBlue);
                solver.RunSimulation(gameB, agent, agent);
                score += (gameB.state == ETriadGameState.BlueWins) ? 2 : (gameB.state == ETriadGameState.BlueDraw) ? 1 : 0;
            }

            return score / (2.0f * NumGamesPerDeck);
        }
    }
}
