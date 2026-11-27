using FFTriadBuddy;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using MgAl2O4.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace TriadBuddyPlugin
{
    /// <summary>
    /// Builds PvP decks for open tournaments and writes them to player's Gold Saucer deck slots 1-4.
    /// Each deck is optimized from owned cards against tournament rules and a pool of strong cards
    /// (same opponent model as PvP hints, see SolverGamePvp).
    /// </summary>
    public class SolverPvpTournamentDecks
    {
        public class TournamentInfo
        {
            public string name = string.Empty;
            public string deckName = string.Empty;
            public int deckIdx;
            public Type[] ruleTypes = Array.Empty<Type>();

            // results, written from worker thread
            public TriadDeck? deck;
            public float winChance;
            public bool isDone;
            public bool isWritten;
        }

        // deck slots 1-4, in this order. Rowena Cup uses roulette (random rules each match): optimize without rules
        public readonly TournamentInfo[] tournaments =
        {
            new() { name = "Durai Memorial", deckName = "PvP Durai", deckIdx = 0, ruleTypes = new[] { typeof(TriadGameModifierOrder), typeof(TriadGameModifierSame) } },
            new() { name = "Spinner's Pull", deckName = "PvP Spinner", deckIdx = 1, ruleTypes = new[] { typeof(TriadGameModifierThreeOpen), typeof(TriadGameModifierSwap) } },
            new() { name = "Rowena Cup Classic", deckName = "PvP Rowena", deckIdx = 2, ruleTypes = Array.Empty<Type>() },
            new() { name = "Manderville Tournament", deckName = "PvP Manderville", deckIdx = 3, ruleTypes = new[] { typeof(TriadGameModifierAllOpen), typeof(TriadGameModifierPlus) } },
        };

        public bool IsRunning { get; private set; }
        public int CurrentIdx { get; private set; } = -1;
        public string? ErrorMessage { get; private set; }

        private TriadDeckOptimizer? currentOptimizer;
        private bool abortRequested;

        public float GetProgress()
        {
            if (!IsRunning)
            {
                return tournaments.All(x => x.isDone) ? 1.0f : 0.0f;
            }

            float currentPct = (currentOptimizer != null) ? (currentOptimizer.GetProgress() / 100.0f) : 0.0f;
            return (Math.Max(0, CurrentIdx) + currentPct) / tournaments.Length;
        }

        public void Abort()
        {
            abortRequested = true;
            currentOptimizer?.AbortProcess();
        }

        public async void Start()
        {
            if (IsRunning)
            {
                return;
            }

            IsRunning = true;
            abortRequested = false;
            ErrorMessage = null;
            foreach (var info in tournaments)
            {
                info.deck = null;
                info.winChance = 0;
                info.isDone = false;
                info.isWritten = false;
            }

            try
            {
                if (PlayerSettingsDB.Get().ownedCards.Count < 5)
                {
                    ErrorMessage = "Owned cards are not known yet, open card collection in game first";
                    return;
                }

                var threatDeck = SolverGamePvp.BuildThreatDeck(TriadCardDB.Get().cards, null);

                for (int idx = 0; idx < tournaments.Length && !abortRequested; idx++)
                {
                    CurrentIdx = idx;
                    await OptimizeDeck(tournaments[idx], threatDeck);

                    if (!abortRequested && tournaments[idx].deck != null)
                    {
                        await WriteDeckToProfile(tournaments[idx]);
                    }
                }
            }
            catch (Exception ex)
            {
                Service.logger.Error(ex, "PvP tournament decks failed");
                ErrorMessage = ex.Message;
            }
            finally
            {
                currentOptimizer = null;
                CurrentIdx = -1;
                IsRunning = false;
            }
        }

        private async Task OptimizeDeck(TournamentInfo info, TriadDeck threatDeck)
        {
            var modDB = TriadGameModifierDB.Get();
            var rules = new List<TriadGameModifier>();
            foreach (var ruleType in info.ruleTypes)
            {
                var ruleOb = modDB.mods.Find(x => x.GetType() == ruleType);
                if (ruleOb != null)
                {
                    rules.Add(ruleOb);
                }
            }

            // optimizer works against npc: fake one with tournament rules and pool of strong cards (5 from pool per match)
            var opponent = new TriadNpc(0, rules, new List<TriadCard>(), threatDeck);
            // one entry per deck slot, null = not locked (empty list = all slots locked, optimizer skips everything!)
            var lockedCards = new List<TriadCard>();
            for (int idx = 0; idx < 5; idx++)
            {
                lockedCards.Add(null!);
            }

            var regionMods = Array.Empty<TriadGameModifier>();

            var optimizer = new TriadDeckOptimizer();
            optimizer.OnFoundDeck += (deck, winChance) =>
            {
                info.deck = deck;
                info.winChance = winChance;
            };

            currentOptimizer = optimizer;
            optimizer.Initialize(opponent, regionMods, lockedCards);
            optimizer.parallelLoadPct = (Service.pluginConfig.DeckOptimizerCPU >= 1.0f) ? -1 : Service.pluginConfig.DeckOptimizerCPU;
            await optimizer.Process(opponent, regionMods, lockedCards);

            if (info.deck == null && optimizer.optimizedDeck != null && optimizer.optimizedDeck.knownCards.Count == 5 && optimizer.optimizedDeck.knownCards.All(x => x != null))
            {
                info.deck = optimizer.optimizedDeck;
            }

            info.isDone = !abortRequested;
            if (info.isDone && info.deck == null)
            {
                ErrorMessage = $"Failed to build deck for {info.name}";
            }
            Logger.WriteLine("PvP tournament deck: {0} => {1} ({2:P0})", info.name, info.deck?.ToString() ?? "none", info.winChance);
        }

        private Task WriteDeckToProfile(TournamentInfo info)
        {
            var deck = info.deck;
            if (deck == null || deck.knownCards.Count != 5 || deck.knownCards.Any(x => x == null))
            {
                return Task.CompletedTask;
            }

            // game functions, needs to run on framework thread
            return Service.framework.RunOnFrameworkThread(() =>
            {
                unsafe
                {
                    var gsModule = GoldSaucerModule.Instance();
                    if (gsModule == null)
                    {
                        ErrorMessage = "Gold Saucer data not available";
                        return;
                    }

                    for (int cardIdx = 0; cardIdx < 5; cardIdx++)
                    {
                        gsModule->SetDeckCard(info.deckIdx, cardIdx, (ushort)deck.knownCards[cardIdx].Id);
                    }

                    gsModule->SetDeckName(info.deckIdx, info.deckName);
                    info.isWritten = true;
                }
            });
        }
    }
}
