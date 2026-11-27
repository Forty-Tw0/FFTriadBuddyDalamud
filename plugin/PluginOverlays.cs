using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFTriadBuddy;
using System.Numerics;

namespace TriadBuddyPlugin
{
    public class PluginOverlays
    {
        public const uint colorWin = 0xFF00FF00;
        public const uint colorDraw = 0xFF00D7FF;
        public const uint colorLose = 0xFF0000FF;
        public const uint colorBoard = 0xFFFF7C00;

        public readonly UIReaderTriadGame uiReaderGame;
        public readonly UIReaderTriadPrep uiReaderPrep;
        public UIReaderTriadDraft? uiReaderDraft;

        // overlay: game board
        private bool hasGameOverlay;
        private uint gameCardColor;
        private int gameCardIdx;
        private bool gameCardOnRedSide;
        private int gameBoardIdx;

        // overlay: deck selection
        private bool hasDeckSelection;

        public PluginOverlays(UIReaderTriadGame uiReaderGame, UIReaderTriadPrep uiReaderPrep)
        {
            this.uiReaderGame = uiReaderGame;
            this.uiReaderPrep = uiReaderPrep;

            if (SolverUtils.solverGame != null)
            {
                SolverUtils.solverGame.OnMoveChanged += OnSolverMove;
            }

            uiReaderPrep.OnDeckSelectionChanged += (active) => hasDeckSelection = active;
        }

        public void OnSolverMove(bool foundMove)
        {
            hasGameOverlay = foundMove;
            if (foundMove && SolverUtils.solverGame != null)
            {
                gameBoardIdx = SolverUtils.solverGame.moveBoardIdx;
                gameCardIdx = SolverUtils.solverGame.moveCardIdx;
                gameCardOnRedSide = SolverUtils.solverGame.isPlayerRed;
                gameCardColor = GetChanceColor(SolverUtils.solverGame.moveWinChance);
            }
            else
            {
                gameBoardIdx = -1;
                gameCardIdx = -1;
            }
        }

        public void OnDraw()
        {
            if (hasGameOverlay)
            {
                DrawGameOverlay();
            }

            if (hasDeckSelection)
            {
                DrawDeckSelectionOverlay();
            }

            if (uiReaderDraft != null && uiReaderDraft.IsVisible && uiReaderDraft.cachedState != null && Service.pluginConfig.ShowDraftPickHints)
            {
                DrawDraftOverlay(uiReaderDraft.cachedState);
            }
        }

        private void DrawGameOverlay()
        {
            // PvP: personal build only, reader reports PvPMatch status there but game state is valid
            bool isValidPvP = (uiReaderGame != null) && (uiReaderGame.status == UIReaderTriadGame.Status.PvPMatch) && Service.pluginConfig.ShowSolverHintsInPvP;
            if (uiReaderGame == null || (uiReaderGame.status != UIReaderTriadGame.Status.NoErrors && !isValidPvP))
            {
                hasGameOverlay = false;
                return;
            }

            if (Service.pluginConfig.ShowSolverHintsInGame)
            {
                // PvP: player can be on red side, solver's card index refers to player's hand
                var (deckCardPos, deckCardSize) = gameCardOnRedSide ?
                    uiReaderGame.GetRedCardPosAndSize(gameCardIdx) :
                    uiReaderGame.GetBlueCardPosAndSize(gameCardIdx);
                var (boardCardPos, boardCardSize) = uiReaderGame.GetBoardCardPosAndSize(gameBoardIdx);

                var drawCardPos = deckCardPos + ImGuiHelpers.MainViewport.Pos;
                var drawBoardPos = boardCardPos + ImGuiHelpers.MainViewport.Pos;

                var drawList = ImGui.GetForegroundDrawList(ImGuiHelpers.MainViewport);
                drawList.AddRect(drawCardPos, drawCardPos + deckCardSize, gameCardColor, 5.0f, ImDrawFlags.RoundCornersAll, 5.0f * ImGuiHelpers.GlobalScale);
                drawList.AddRect(drawBoardPos, drawBoardPos + boardCardSize, colorBoard, 5.0f, ImDrawFlags.RoundCornersAll, 5.0f * ImGuiHelpers.GlobalScale);
            }
        }

        private void DrawDeckSelectionOverlay()
        {
            if (uiReaderPrep == null || uiReaderPrep.cachedState == null || SolverUtils.solverPreGameDecks == null)
            {
                hasDeckSelection = false;
                return;
            }

            var drawList = ImGui.GetForegroundDrawList(ImGuiHelpers.MainViewport);
            const int padding = 5;
            var hintTextOffset = new Vector2(padding, padding);

            for (int idx = 0; idx < uiReaderPrep.cachedState.decks.Count; idx++)
            {
                var deckState = uiReaderPrep.cachedState.decks[idx];
                if (SolverUtils.solverPreGameDecks.preGameDecks.TryGetValue(deckState.id, out var deckData))
                {
                    bool isSolverReady = deckData.chance.score > 0;
                    var hintText = !isSolverReady ? "..." : deckData.chance.winChance.ToString("P0");
                    uint hintColor = !isSolverReady ? 0xFFFFFFFF : GetChanceColor(deckData.chance);

                    var hintTextSize = ImGui.CalcTextSize(hintText);
                    var hintRectSize = hintTextSize;
                    hintRectSize.X += padding * 2;
                    hintRectSize.Y += padding * 2;

                    var hintPos = deckState.screenPos + ImGuiHelpers.MainViewport.Pos;
                    hintPos.X += padding;
                    hintPos.Y += (deckState.screenSize.Y - hintTextSize.Y) / 2;

                    drawList.AddRectFilled(hintPos, hintPos + hintRectSize, 0x80000000, 5.0f, ImDrawFlags.RoundCornersAll);
                    drawList.AddText(hintPos + hintTextOffset, hintColor, hintText);
                }
            }
        }

        private void DrawDraftOverlay(UIReaderTriadDraft.State state)
        {
            var solver = SolverUtils.solverDraftPicks;
            if (solver == null)
            {
                return;
            }

            var drawList = ImGui.GetForegroundDrawList(ImGuiHelpers.MainViewport);
            const int padding = 5;
            var scores = solver.optionScores;
            var bestOptions = solver.bestOptions;

            for (int setIdx = 0; setIdx < UIReaderTriadDraft.NumSets; setIdx++)
            {
                for (int optIdx = 0; optIdx < UIReaderTriadDraft.NumOptions; optIdx++)
                {
                    var optPos = state.optionPos[setIdx][optIdx] + ImGuiHelpers.MainViewport.Pos;
                    var optSize = state.optionSize[setIdx][optIdx];
                    if (optSize.X <= 0 || optSize.Y <= 0)
                    {
                        continue;
                    }

                    float score = scores[setIdx][optIdx];
                    bool isBest = bestOptions[setIdx] == optIdx;
                    var hintText = (score < 0) ? "..." : score.ToString("P0");
                    uint hintColor = (score < 0) ? 0xFFFFFFFF : isBest ? colorWin : 0xFFC0C0C0;

                    if (isBest)
                    {
                        drawList.AddRect(optPos, optPos + optSize, colorWin, 5.0f, ImDrawFlags.RoundCornersAll, 4.0f * ImGuiHelpers.GlobalScale);
                    }

                    var hintTextSize = ImGui.CalcTextSize(hintText);
                    var hintPos = new Vector2(optPos.X + (optSize.X - hintTextSize.X) / 2 - padding, optPos.Y + padding);
                    drawList.AddRectFilled(hintPos, hintPos + hintTextSize + new Vector2(padding * 2, padding * 2), 0xC0000000, 5.0f, ImDrawFlags.RoundCornersAll);
                    drawList.AddText(hintPos + new Vector2(padding, padding), hintColor, hintText);
                }
            }
        }

        public uint GetChanceColor(SolverResult chance)
        {
            return (chance.expectedResult == ETriadGameState.BlueWins) ? colorWin :
                (chance.expectedResult == ETriadGameState.BlueDraw) ? colorDraw :
                colorLose;
        }
    }
}
