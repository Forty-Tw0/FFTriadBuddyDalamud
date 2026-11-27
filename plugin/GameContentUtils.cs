using FFXIVClientStructs.FFXIV.Client.Game;
using MgAl2O4.Utils;
using System;

namespace TriadBuddyPlugin
{
    public static class GameContentUtils
    {
        private static uint cachedCfcId = uint.MaxValue;
        private static bool cachedIsOpenTournament;

        /// <summary>
        /// Current duty is Triple Triad Open Tournament (checked by english duty name, works with any client language)
        /// </summary>
        public static unsafe bool IsOpenTournament()
        {
            var gameMain = GameMain.Instance();
            if (gameMain == null)
            {
                return false;
            }

            uint cfcId = gameMain->CurrentContentFinderConditionId;
            if (cfcId != cachedCfcId)
            {
                cachedCfcId = cfcId;
                cachedIsOpenTournament = false;

                if (cfcId != 0)
                {
                    var sheet = Service.dataManager.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>(Dalamud.Game.ClientLanguage.English);
                    var name = sheet?.GetRowOrDefault(cfcId)?.Name.ToString() ?? "";
                    cachedIsOpenTournament = name.Contains("open tournament", StringComparison.OrdinalIgnoreCase);
                    Logger.WriteLine("Duty: {0} '{1}', open tournament:{2}", cfcId, name, cachedIsOpenTournament);
                }
            }

            return cachedIsOpenTournament;
        }
    }
}
