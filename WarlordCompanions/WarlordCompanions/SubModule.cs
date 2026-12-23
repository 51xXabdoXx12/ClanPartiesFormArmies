using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace ClanArmiesDeployed
{
    public class SubModule : MBSubModuleBase
    {
        private static readonly Harmony HarmonyInstance =
            new Harmony("mod.CompanionLeadArmy");
        protected override void OnSubModuleLoad()
        {
            base.OnSubModuleLoad();

            // Version banner FIRST, before anything that can fail. If Harmony patching
            // throws, the log still names which builds were running, which is the first
            // question any bug report has to answer.
            ModLogger.LogSessionHeader();

            HarmonyInstance.PatchAll(typeof(SubModule).Assembly);
            ModLogger.Log("=== CompanionLeadArmy loaded; Harmony patches applied. ===");
        }

        protected override void OnGameStart(Game game, IGameStarter starter)
        {
            if (starter is CampaignGameStarter campaignGameStarter)
            {
                var behavior = new PlayerClanArmyBehavior();
                campaignGameStarter.AddBehavior(behavior);
                PlayerClanArmyBehavior.Instance = behavior;

                // Marshal system conversation (only active when the MCM "Marshal
                // system" option is enabled — the line's condition hides it in auto).
                PlayerClanArmyBehavior.AddMarshalDialogs(campaignGameStarter);   // AddDialogs() does not exist in this game version
            }
        }

    }
}