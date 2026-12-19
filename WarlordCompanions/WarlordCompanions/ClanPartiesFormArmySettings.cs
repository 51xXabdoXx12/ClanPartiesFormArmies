using MCM.Abstractions.Attributes;
using MCM.Abstractions.Attributes.v2;
using MCM.Abstractions.Base.Global;

namespace ClanArmiesDeployed
{
    public class ClanPartiesFormArmySettings : AttributeGlobalSettings<ClanPartiesFormArmySettings>
    {
        public override string DisplayName => "Companion Lead Army";
        public override string Id => "CompanionLeadArmySettings";
        public override string FolderName => "CompanionLeadArmy";
        public override string FormatType => "json";

        [SettingPropertyBool("{=CLANARMY_OWN_PARTIES_NAME}Allow your own clan's parties to join", Order = 0, RequireRestart = false,
            HintText = "{=CLANARMY_OWN_PARTIES_HINT}If enabled, parties led by your own clan's heroes can also be invited.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public bool AllowOwnClanPartiesToJoin { get; set; } = true;

        [SettingPropertyBool("{=CLANARMY_CONFIRM_NAME}Ask before forming an army", Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_CONFIRM_HINT}If enabled, you'll get a Yes/No prompt before the army is formed.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public bool ConfirmArmyCreation { get; set; } = true;

    }
}