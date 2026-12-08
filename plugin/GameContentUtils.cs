using FFXIVClientStructs.FFXIV.Client.Game;
using MgAl2O4.Utils;
using System;

namespace TriadBuddyPlugin
{
    public static class GameContentUtils
    {
        private static uint cachedCfcId = uint.MaxValue;
        private static bool cachedIsOpenTournament;
        private static bool cachedIsPvPDuty;

        /// <summary>
        /// Current duty is Triple Triad Open Tournament (checked by english duty name, works with any client language)
        /// </summary>
        public static bool IsOpenTournament()
        {
            UpdateDutyInfo();
            return cachedIsOpenTournament;
        }

        /// <summary>
        /// Current duty is a PvP triad duty: "The Triple Triad Battlehall" (ranked biweekly tournaments) or open tournament.
        /// Invitational Parlor (npc tournaments) is not included.
        /// </summary>
        public static bool IsPvPDuty()
        {
            UpdateDutyInfo();
            return cachedIsPvPDuty;
        }

        private static unsafe void UpdateDutyInfo()
        {
            var gameMain = GameMain.Instance();
            if (gameMain == null)
            {
                return;
            }

            uint cfcId = gameMain->CurrentContentFinderConditionId;
            if (cfcId != cachedCfcId)
            {
                cachedCfcId = cfcId;
                cachedIsOpenTournament = false;
                cachedIsPvPDuty = false;

                if (cfcId != 0)
                {
                    var sheet = Service.dataManager.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>(Dalamud.Game.ClientLanguage.English);
                    var name = sheet?.GetRowOrDefault(cfcId)?.Name.ToString() ?? "";
                    cachedIsOpenTournament = name.Contains("open tournament", StringComparison.OrdinalIgnoreCase);
                    cachedIsPvPDuty = cachedIsOpenTournament || name.Contains("battlehall", StringComparison.OrdinalIgnoreCase);
                    Logger.WriteLine("Duty: {0} '{1}', open tournament:{2}, pvp:{3}", cfcId, name, cachedIsOpenTournament, cachedIsPvPDuty);
                }
            }
        }
    }
}
