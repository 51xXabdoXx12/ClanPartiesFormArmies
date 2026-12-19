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

            // Also stamp our version into EE-Core's own debug-compat.log, so that file is
            // self-describing when a user posts it.
        }

        /// <summary>
        /// Writes this module's version into EE-Core's debug-compat.log.
        ///
        /// Isolated in its own [NoInlining] method on purpose. This is the ONLY place in
        /// OnSubModuleLoad that names an EE-Core type, and the JIT resolves every type token
        /// in a method body when that method is first entered - before any of its code runs.
        /// Inline this call and a missing or mismatched EE-Core would kill OnSubModuleLoad
        /// outright, taking Harmony patching and our own logging with it. A try/catch in the
        /// same method could not catch that. Kept separate, the worst case is that this one
        /// banner is missing and everything else still loads.
        /// </summary>

        protected override void OnGameStart(Game game, IGameStarter starter)
        {
            if (starter is CampaignGameStarter campaignGameStarter)
            {
                campaignGameStarter.AddBehavior(new PlayerClanArmyBehavior());

            }
        }

    }
}