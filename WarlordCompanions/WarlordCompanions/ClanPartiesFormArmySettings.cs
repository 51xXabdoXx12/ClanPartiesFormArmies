using MCM.Abstractions.Attributes;
using MCM.Abstractions.Attributes.v2;
using MCM.Abstractions.Base.Global;
using TaleWorlds.Localization;

namespace ClanArmiesDeployed
{
    public class ClanPartiesFormArmySettings : AttributeGlobalSettings<ClanPartiesFormArmySettings>
    {
        public override string DisplayName => new TextObject("{=CLANARMY_SETTINGS_NAME}Companion Lead Army").ToString();
        public override string Id => "CompanionLeadArmySettings";
        public override string FolderName => "CompanionLeadArmy";
        public override string FormatType => "json";

        // ──────────────────────────────── General ────────────────────────────────

        [SettingPropertyBool("{=CLANARMY_AUTO_FORM_NAME}Form armies automatically", Order = 0, RequireRestart = false,
            HintText = "{=CLANARMY_AUTO_FORM_HINT}Master switch. If disabled, the mod stays idle and never forms an army on its own. Default: enabled.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_GENERAL}General", GroupOrder = 0)]
        public bool AutoFormArmies { get; set; } = true;

        [SettingPropertyBool("{=CLANARMY_NOTIFICATIONS_NAME}Show army status messages", Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_NOTIFICATIONS_HINT}If enabled, the mod reports army events (formed, marching, resting, cohesion upkeep, disbanding) in the message log. Default: enabled.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_GENERAL}General")]
        public bool ShowNotifications { get; set; } = true;

        // ───────────────────────────── Army Formation ────────────────────────────

        [SettingPropertyBool("{=CLANARMY_OWN_PARTIES_NAME}Allow your own clan's parties to join", Order = 0, RequireRestart = false,
            HintText = "{=CLANARMY_OWN_PARTIES_HINT}If enabled, parties led by your own clan's heroes can also be invited into the auto-formed army.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation", GroupOrder = 1)]
        public bool AllowOwnClanPartiesToJoin { get; set; } = true;

        [SettingPropertyBool("{=CLANARMY_CONFIRM_NAME}Ask before forming an army", Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_CONFIRM_HINT}If enabled, you'll get a Yes/No prompt before the army is formed.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public bool ConfirmArmyCreation { get; set; } = true;

        [SettingPropertyInteger("{=CLANARMY_MIN_LEADER_SIZE_NAME}Minimum leader party size", 40, 200, Order = 2, RequireRestart = false,
            HintText = "{=CLANARMY_MIN_LEADER_SIZE_HINT}The clan hero who leads the army must have at least this many troops in his party. Raise it to make sure only well-stocked parties lead. Default: 80.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public int MinLeaderPartySize { get; set; } = 80;

        [SettingPropertyInteger("{=CLANARMY_MIN_PARTY_SIZE_NAME}Minimum size to join", 20, 150, Order = 3, RequireRestart = false,
            HintText = "{=CLANARMY_MIN_PARTY_SIZE_HINT}Only parties with at least this many troops are invited to the army. Raise it for elite-only armies, lower it for bigger hordes. Default: 50.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public int MinPartySizeToJoin { get; set; } = 50;

        [SettingPropertyInteger("{=CLANARMY_INFLUENCE_REQ_NAME}Influence needed to form", 0, 200, Order = 4, RequireRestart = false,
            HintText = "{=CLANARMY_INFLUENCE_REQ_HINT}Your clan needs at least this much Influence before the army can be formed. Default: 30.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public int InfluenceRequiredToForm { get; set; } = 30;

        [SettingPropertyInteger("{=CLANARMY_MAX_PARTIES_NAME}Maximum parties in the army", 2, 40, Order = 5, RequireRestart = false,
            HintText = "{=CLANARMY_MAX_PARTIES_HINT}Hard cap on how many parties the clan army may contain. The mod rolls a random army size (usually 7-35 parties) which is clamped to this value. Default: 35.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public int MaxPartiesInArmy { get; set; } = 35;

        [SettingPropertyBool("{=CLANARMY_MARSHAL_NAME}Marshal system", Order = 6, RequireRestart = false,
            HintText = "{=CLANARMY_MARSHAL_HINT}Default: disabled (auto mode — no conversation appears). If enabled, talk to the elder notable in one of your own towns and choose one of your companions to be your marshal: the marshal's party then leads the mod's army instead of the biggest clan party.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_FORMATION}Army Formation")]
        public bool MarshalSystemEnabled { get; set; } = false;

        // ────────────────────────────── Army Behavior ────────────────────────────

        [SettingPropertyBool("{=CLANARMY_FRIENDLY_SETTLE_NAME}Recruit parties resting in friendly settlements", Order = 0, RequireRestart = false,
            HintText = "{=CLANARMY_FRIENDLY_SETTLE_HINT}If enabled, parties that are currently inside a friendly (not besieged) settlement can also be invited. Disable to only invite parties out in the field. Default: enabled.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_BEHAVIOR}Army Behavior", GroupOrder = 2)]
        public bool AllowPartiesInFriendlySettlements { get; set; } = true;

        [SettingPropertyInteger("{=CLANARMY_GATHER_DAYS_NAME}Days to wait for the army to gather", 0, 7, Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_GATHER_DAYS_HINT}After the army is formed, how many days it waits for the invited parties to gather before marching. 0 = march immediately. Default: 3.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_BEHAVIOR}Army Behavior")]
        public int GatherWaitDays { get; set; } = 3;

        [SettingPropertyBool("{=CLANARMY_COHESION_NAME}Automatically pay for army cohesion", Order = 2, RequireRestart = false,
            HintText = "{=CLANARMY_COHESION_HINT}If enabled, the mod spends Influence to keep the army together when cohesion runs low. Disable to save Influence (the army may disband when cohesion hits zero). Default: enabled.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_BEHAVIOR}Army Behavior")]
        public bool AutoMaintainCohesion { get; set; } = true;

        [SettingPropertyFloatingInteger("{=CLANARMY_COST_MULT_NAME}Influence cost multiplier", 0.5f, 3f, Order = 3, RequireRestart = false,
            HintText = "{=CLANARMY_COST_MULT_HINT}Scales every Influence cost the mod charges (invites and cohesion upkeep). Lower = cheaper armies, higher = more expensive. Default: 1.0.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_BEHAVIOR}Army Behavior")]
        public float InfluenceCostMultiplier { get; set; } = 1.0f;

        // ─────────────────────────────── Siege & War ─────────────────────────────

        [SettingPropertyInteger("{=CLANARMY_WAR_DELAY_NAME}Days to wait after war is declared", 0, 7, Order = 0, RequireRestart = false,
            HintText = "{=CLANARMY_WAR_DELAY_HINT}How many days the clan waits before deploying its army when a war starts. 0 = deploy at the next daily tick. Default: 1.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_SIEGE}Siege & War", GroupOrder = 3)]
        public int WarDelayDays { get; set; } = 1;

        [SettingPropertyFloatingInteger("{=CLANARMY_SIEGE_RATIO_NAME}Strength ratio needed to besiege", 1f, 6f, Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_SIEGE_RATIO_HINT}The army only besieges a settlement when its strength is at least this many times the defender's strength (garrison, militia and walls). Higher = more cautious, lower = bolder. Default: 3.0.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_SIEGE}Siege & War")]
        public float SiegeStrengthRatio { get; set; } = 3.0f;

        // ───────────────────────────── Rest & Recovery ───────────────────────────

        [SettingPropertyBool("{=CLANARMY_REST_NAME}Rest and recover when too weak", Order = 0, RequireRestart = false, IsToggle = true,
            HintText = "{=CLANARMY_REST_HINT}If enabled, an army that is too weak to besiege anything rests in a friendly settlement to heal and recruit before trying again. Disable to keep the army on the move at all times. Default: enabled.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_REST}Rest & Recovery", GroupOrder = 4)]
        public bool AutoRestEnabled { get; set; } = true;

        [SettingPropertyInteger("{=CLANARMY_REST_DAYS_NAME}Maximum rest duration (days)", 1, 7, Order = 1, RequireRestart = false,
            HintText = "{=CLANARMY_REST_DAYS_HINT}How long the army may rest before it disbands if it is still too weak to besiege. Default: 4.")]
        [SettingPropertyGroup("{=CLANARMY_GROUP_REST}Rest & Recovery")]
        public int RestMaxDays { get; set; } = 4;
    }
}
