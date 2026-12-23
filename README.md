# ClanPartiesFormArmies — Companion Lead Army

A Mount & Blade II: Bannerlord mod. While your kingdom is at war, the mod forms a
clan army led by one of your clan's heroes (not the player), gathers eligible
kingdom parties under it, and runs its campaign: cohesion upkeep, siege target
selection (automatic or player-chosen priorities), rest & recovery when too weak,
and naval travel when a ports/ships setup is available.

The mod Page
https://www.nexusmods.com/mountandblade2bannerlord/mods/14753?tab=description

## Requirements

- Mount & Blade II: Bannerlord
- [Mod Configuration Menu (MCM)](https://www.nexusmods.com/mountandblade2bannerlord/mods/612) v5 — the mod's settings live in **Options → Mod Settings → Companion Lead Army**

## Installation

1. Copy this folder into your Bannerlord `Modules/` directory as `Modules/CompanionLeadArmy`
   (the folder name must match the module `Id` declared in `SubModule.xml`).
2. Keep `SubModule.xml` at the folder root, next to `ModuleData/`.
3. Build the solution in **Release** — the project outputs `WarlordCompanions.dll`
   straight into `Modules/CompanionLeadArmy/bin/Win64_Shipping_Client/`.
4. Enable **Companion Lead Army** in the launcher's mod loader, below MCM/ButterLib.

> If you already keep your own `SubModule.xml` from an older install, prefer yours —
> only the folder name and the `Id` value must stay `CompanionLeadArmy`.

## Mod settings

Everything below can be changed in-game through MCM (and is saved as JSON in the
game's ModSettings folder). Defaults match the mod's original behavior.

### General

| Setting | Default | What it does |
|---|---|---|
| Form armies automatically | enabled | Master switch. When disabled the mod stays idle and never forms an army on its own. |
| Show army status messages | enabled | Toggles the mod's status messages (army formed, resting, cohesion upkeep, disbanding) in the message log. |

### Army Formation

| Setting | Default | What it does |
|---|---|---|
| Allow your own clan's parties to join | enabled | Whether parties led by your own clan's heroes can be invited too. |
| Ask before forming an army | enabled | Shows a prompt (auto targets / manual priority targets / not yet) before the army is formed. |
| Minimum leader party size | 80 | The clan hero who leads the army needs at least this many troops. |
| Minimum size to join | 50 | Only parties with at least this many troops are invited. |
| Influence needed to form | 30 | Clan Influence required before the army can be formed. |
| Maximum parties in the army | 35 | Hard cap on army size; the random size roll (usually 7–35 parties) is clamped to this. |
| Marshal system | disabled | In Marshal mode, talk to the elder notable of your own town to appoint one of your companions as marshal — his party then leads the mod's army. In auto mode (default) no such conversation appears. |

### Army Behavior

| Setting | Default | What it does |
|---|---|---|
| Recruit parties resting in friendly settlements | enabled | Allow inviting parties that are currently inside a friendly (not besieged) settlement. |
| Days to wait for the army to gather | 3 | Days to wait for invited parties to gather before marching (0 = march immediately). |
| Automatically pay for army cohesion | enabled | Spend Influence to keep the army together when cohesion runs low — free when the army contains only your own clan's parties. |
| Influence cost multiplier | 1.0 | Scales every Influence cost the mod charges (invites and cohesion upkeep). Inviting your own clan's parties costs no Influence. |

### Siege & War

| Setting | Default | What it does |
|---|---|---|
| Days to wait after war is declared | 1 | Delay before deploying the army when a war starts (0 = deploy at the next daily tick). |
| Strength ratio needed to besiege | 3.0 | The army only besieges a settlement when it is at least this many times stronger than the garrison. Higher = more cautious. |

### Rest & Recovery

| Setting | Default | What it does |
|---|---|---|
| Rest and recover when too weak | enabled | When nothing is besiegeable, the army rests in a friendly settlement to heal and recruit. Disable to keep the army moving at all times. |
| Maximum rest duration (days) | 4 | How long the army may rest before it disbands if still too weak to besiege. |

## Logs

Each session appends to `Logs/CompanionLeadArmy_Log.txt` inside the mod's own
folder in `Modules`, including the mod/game versions that were running.

## Localization (for translators)

`ModuleData/Languages/EN/std_clanarmy.xml` is the complete English source file:
all 97 `{=KEY}` strings the game code references (settings names and hints,
in-game messages, popups, buttons, and the 23 army-formation flavor messages).

To translate the mod into another language:

1. Copy the file to `ModuleData/Languages/<LANG>/` inside the mod folder.
2. Change `<tag language="English" />` to your language's name.
3. Translate each `text="..."` value — keep the `{PLACEHOLDER}` variables
   (`{LEADER}`, `{COUNT}`, `{COST}`, `{NAMES}`, ...) exactly as they are.

Any key without a translation automatically falls back to the English text.
