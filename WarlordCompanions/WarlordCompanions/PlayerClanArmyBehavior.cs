using ClanArmiesDeployed;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CampaignBehaviors;
using TaleWorlds.CampaignSystem.CharacterCreationContent;
using TaleWorlds.CampaignSystem.Extensions;
using TaleWorlds.CampaignSystem.GameState;
using TaleWorlds.CampaignSystem.Map;
using TaleWorlds.CampaignSystem.MapEvents;
using TaleWorlds.CampaignSystem.Naval;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Siege;
using TaleWorlds.Core;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.ModuleManager;
using TaleWorlds.MountAndBlade.Diamond.Ranked;
using TaleWorlds.ObjectSystem;
using TaleWorlds.SaveSystem;

namespace ClanArmiesDeployed
{
    public class PlayerClanArmyBehavior : CampaignBehaviorBase
    {
        private const int CheckIntervalDays = 1;
        private int _dayCounter = 0;
        internal bool _armyDeployed = false;
        private Army _clanArmy = null;

        // ---- Mod settings (MCM) with a safe fallback when the settings provider is not ready ----
        private static ClanPartiesFormArmySettings _fallbackSettings;

        private static ClanPartiesFormArmySettings Settings
        {
            get
            {
                var instance = ClanPartiesFormArmySettings.Instance;
                if (instance != null) return instance;
                if (_fallbackSettings == null) _fallbackSettings = new ClanPartiesFormArmySettings();
                return _fallbackSettings;
            }
        }

        // Every mod message goes through here so the "Show army status messages"
        // setting can switch them all off in one place.
        private static void ShowModMessage(TextObject message)
        {
            try
            {
                if (!Settings.ShowNotifications) return;
                InformationManager.DisplayMessage(new InformationMessage(
                    message.ToString(),
                    TaleWorlds.Library.Color.FromUint(0xFFD700FF)));
            }
            catch { /* messaging must never crash the game */ }
        }

        // Localized settlement type labels for the siege-target pickers.
        private static string SettlementTypeLabel(bool isTown)
        {
            return isTown
                ? new TextObject("{=CLANARMY_TYPE_TOWN}Town").ToString()
                : new TextObject("{=CLANARMY_TYPE_CASTLE}Castle").ToString();
        }

        // Localized "distance on the map" label, e.g. "(123m)".
        private static string DistanceLabel(int distance)
        {
            return new TextObject("{=CLANARMY_DIST_LABEL}({DIST}m)")
                .SetTextVariable("DIST", distance).ToString();
        }

        public override void RegisterEvents()
        {
            CampaignEvents.DailyTickEvent.AddNonSerializedListener(this, OnDailyTick);
            CampaignEvents.HourlyTickEvent.AddNonSerializedListener(this, OnHourlyTick);  // ← NEW
            CampaignEvents.WarDeclared.AddNonSerializedListener(this, OnWarDeclared);

            CampaignEvents.MakePeace.AddNonSerializedListener(this, OnPeaceMade);
            CampaignEvents.ArmyDispersed.AddNonSerializedListener(this, OnArmyDispersed);
            CampaignEvents.ArmyCreated.AddNonSerializedListener(this, OnArmyCreated);  // ← NEW
            CampaignEvents.ArmyCreated.AddNonSerializedListener(this, a => ForgetOrders(a));
            CampaignEvents.ArmyDispersed.AddNonSerializedListener(this, (a, reason, leaderRemoved) => ForgetOrders(a));
        }
        private void ForgetOrders(Army a)
        {
            if (a == null) return;
            if (a.LeaderParty != null) _lastOrders.Remove(a.LeaderParty);
            foreach (var m in a.Parties.ToList()) _lastOrders.Remove(m);
        }
        private void OnArmyCreated(Army army)
        {
            try
            {
                if (!IsPlayerReady()) return;
                if (army == null || army.LeaderParty == null) return;

                // Skip if this is our own clan's army
                if (army.LeaderParty.LeaderHero?.Clan == Clan.PlayerClan) return;

                var playerClan = Clan.PlayerClan;

                // Find all player clan parties in this army and remove them
                foreach (var party in army.Parties.ToList())
                {
                    if (party != null &&
                        party.LeaderHero != null &&
                        party.LeaderHero.Clan == playerClan &&
                        party != army.LeaderParty)
                    {
                        party.Army = null;
                    }
                }
            }
            catch (Exception e)
            {
                ModLogger.LogError("onarmycreated", e);  // ← NEW

            }
        }
        public override void SyncData(IDataStore store)
        {
            store.SyncData("pca_dayCounter", ref _dayCounter);
            store.SyncData("pca_armyDeployed", ref _armyDeployed);
            store.SyncData("pca_warJustDeclared", ref _warJustDeclared);
            store.SyncData("pca_warDelayCounter", ref _warDelayCounter);
            store.SyncData("pca_startupWarChecked", ref _startupWarChecked);
            store.SyncData("pca_retryDayCounter", ref _retryDayCounter);
            store.SyncData("pca_armyWaitDays", ref _armyWaitDays);
            store.SyncData("pca_playerChosenSiegeTargets", ref _playerChosenSiegeTargets);
            store.SyncData("pca_dissolveCooldownDays", ref _dissolveCooldownDays);
            store.SyncData("pca_createArmyRetryCooldownDays", ref _createArmyRetryCooldownDays); // ← NEW
            store.SyncData("pca_firstArmyFormed", ref _firstArmyFormed); // ← bonus: this was also missing
            store.SyncData("pca_shouldRetryArmy", ref _shouldRetryArmy);
            store.SyncData("pca_invitedPartiesPending", ref _invitedPartiesPending);
            int restPhaseInt = (int)_restPhase;
            store.SyncData("pca_restPhase", ref restPhaseInt);
            // The enum was converted to int for storage — write it back on load, or
            // every save made mid-rest silently cancels the rest on the next load.
            if (!store.IsSaving) _restPhase = (RestPhase)restPhaseInt;
            store.SyncData("pca_restSettlement", ref _restSettlement);
            store.SyncData("pca_restStartHours", ref _restStartHours);
            store.SyncData("pca_lastRestEndHours", ref _lastRestEndHours);
            // Manual-targeting / no-disband protection must survive save/load, otherwise
            // a freshly loaded game could disband the army right away (issue: these
            // fields were never persisted).
            store.SyncData("pca_awaitingManualTargets", ref _awaitingManualTargets);
            store.SyncData("pca_manualTargetingStartHours", ref _manualTargetingStartHours);
            store.SyncData("pca_noDisbandUntilHours", ref _noDisbandUntilHours);
            store.SyncData("pca_marshalHero", ref _marshalHero);


            if (!store.IsSaving && _clanArmy == null)
                _armyDeployed = false;
            // Save the leader party, not the Army object itself — but never overwrite a
            // still-valid formation-time ref (the engine may have handed leadership
            // to someone else in the meantime).
            if (store.IsSaving && _clanArmy?.LeaderParty != null && !_clanArmy.LeaderParty.IsMainParty
                && (_clanArmyLeaderPartyRef == null || _clanArmyLeaderPartyRef.Army != _clanArmy))
                _clanArmyLeaderPartyRef = _clanArmy.LeaderParty;

            store.SyncData("pca_clanArmyLeaderParty", ref _clanArmyLeaderPartyRef);

            if (!store.IsSaving)
            {
                // Reconstruct _clanArmy from the restored leader party after loading
                if (_clanArmyLeaderPartyRef != null &&
                    _clanArmyLeaderPartyRef.IsActive &&
                    _clanArmyLeaderPartyRef.Army != null &&
                    _clanArmyLeaderPartyRef.LeaderHero?.Clan == Clan.PlayerClan)
                {
                    _clanArmy = _clanArmyLeaderPartyRef.Army;
                }
                else
                {
                    _clanArmy = null;
                }
            }

            if (!store.IsSaving)
            {
                // The target-pick inquiry cannot survive save/load — drop the flag so
                // the army does not idle up to 24 game-hours waiting for a window
                // that no longer exists.
                _awaitingManualTargets = false;
            }

            if (!store.IsSaving && _clanArmy == null)
            {
                _armyDeployed = false;
                ResetRestState();
            }
        }




        private bool IsPlayerReady()
        {
            try
            {
                if (Hero.MainHero == null || !Hero.MainHero.IsAlive) return false;
                if (Clan.PlayerClan == null) return false;
                var mp = MobileParty.MainParty;
                if (mp == null || !mp.IsActive) return false;
                return true;
            }
            catch { return false; }
        }


        private bool IsPlayerInArmy()
        {
            try
            {
                if (_clanArmy == null) return false;
                var mainParty = MobileParty.MainParty;
                if (mainParty == null) return false;
                return mainParty.Army == _clanArmy;
            }
            catch { return false; }
        }

        // Returns the closest friendly coastal town/castle with a port, or null.
                private Settlement GetNearestFriendlyPort(IFaction warFaction, MobileParty leader)
        {
            bool inEnemy = IsInEnemyTerritory(leader, warFaction);

            Func<Settlement, bool> validPort = s => s != null
                && s.HasPort
                && !s.IsHideout
                && s.MapFaction != null
                && (inEnemy
                    // داخل أرض العدو: القرى فقط (أي فصيل)، ولا مدن عدو
                    ? (s.IsVillage
                        || (s.IsTown && !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction)))
                    // خارج أرض العدو: مدن وقرى الصديق والمحايد
                    : ((s.IsTown || s.IsVillage)
                        && !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction)));

            // Stick with the port already chosen for this trip while it stays valid —
            // recomputing the "nearest" every tick made the army hop between ports
            // mid-route (enter a port, immediately ride out to another one).
            if (_committedPort != null && validPort(_committedPort)) return _committedPort;

            var port = Settlement.All.Where(validPort)
                .OrderBy(s => s.Position.DistanceSquared(leader.Position))
                .FirstOrDefault();
            _committedPort = port;
            return port;
        }
        private bool IsInEnemyTerritory(MobileParty leader, IFaction warFaction)
        {
            var nearest = Settlement.All
                .Where(s => s != null && s.MapFaction != null)
                .OrderBy(s => s.Position.DistanceSquared(leader.Position))
                .FirstOrDefault();

            return nearest != null && FactionManager.IsAtWarAgainstFaction(warFaction, nearest.MapFaction);
        }
        // Ensures a ship-equipped leader departs from a port before sailing.
        // Returns true if the leader is already in a valid departure state (at sea or in port).
        // Returns false if it was sent to a port first, so the caller should stop this tick.
        private bool EnsureNavalDeparture(MobileParty leader, IFaction warFaction)
        {
            if (leader == null) return false;
            if (leader.IsCurrentlyAtSea) return true;
            if (leader.CurrentSettlement != null && leader.CurrentSettlement.HasPort) return true;

            var port = GetNearestFriendlyPort(warFaction, leader);
            if (port != null && IsPartyActionReady(leader))
            {
                OrderVisit(
                    leader, port, MobileParty.NavigationType.Default, false, false);

            }
            return false;
        }

        // The native engine periodically re-evaluates army leadership (based on
        // leadership skill/renown/troop count) and can silently reassign
        // Army.LeaderParty away from our chosen NPC — onto the player (MainParty
        // usually outscores the NPC on leadership/renown once the player joins),
        // or onto another lord of the kingdom. LeaderParty has no public setter
        // in this engine version, so this corrects it via the backing field.
        private void EnsureCorrectArmyLeader()
        {
            try
            {
                if (_clanArmy == null) return;
                // The ref must still belong to THIS army — otherwise it is stale
                // (a previous army's leader) and forcing it back would corrupt command.
                if (_clanArmyLeaderPartyRef == null || !_clanArmyLeaderPartyRef.IsActive
                    || _clanArmyLeaderPartyRef.Army != _clanArmy) return;

                // Intervene on ANY handover (player OR another lord) back to our chosen leader.
                if (_clanArmy.LeaderParty != _clanArmyLeaderPartyRef)
                {
                    var prop = typeof(Army).GetProperty("LeaderParty");
                    if (prop != null && prop.CanWrite)
                    {
                        prop.SetValue(_clanArmy, _clanArmyLeaderPartyRef);
                    }
                    else
                    {
                        var backingField = typeof(Army).GetField("<LeaderParty>k__BackingField",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (backingField != null)
                        {
                            backingField.SetValue(_clanArmy, _clanArmyLeaderPartyRef);
                        }
                    }


                }
            }
            catch (Exception e)
            {
                ModLogger.LogError("EnsureCorrectArmyLeader", e);
            }
        }

        // True when the mod's army exists, is active, and finished gathering —
        // the gate used before an order push so the leader never marches off
        // while invited parties are still travelling to it.
        private bool ArmyCanActNow()
        {
            if (_clanArmy == null || _clanArmy.LeaderParty == null || !_clanArmy.LeaderParty.IsActive)
                return false;
            if (_armyWaitDays < Settings.GatherWaitDays)
            {
                bool allGathered = _invitedPartiesPending.Count == 0 ||
                    _invitedPartiesPending.All(p =>
                        p == null ||
                        !p.IsActive ||
                        p.Army != _clanArmy ||
                        (_clanArmy.LeaderParty != null &&
                         p.Position.Distance(_clanArmy.LeaderParty.Position) < 2f));
                if (!allGathered) return false;
            }
            return true;
        }
        private void OnHourlyTick()
        {
            var playerClan = Clan.PlayerClan;
            IFaction warFaction = playerClan?.Kingdom != null ? (IFaction)playerClan.Kingdom : (IFaction)playerClan;
            try
            {
                // ── NEW: prevent dissolve while marching far from enemy territory ──
                // Cohesion decays on the engine's own clock, but we only pay to restore
                // it once a day — if the army is a long way from the front, it can hit
                // 0 and disperse before our daily upkeep ever runs. This catches that.

                if (_clanArmy != null && _clanArmy.LeaderParty != null && _clanArmy.LeaderParty.IsActive)
                {
                    const float farDistanceThreshold = 30f; // tune to your map scale
                    const float emergencyCohesionFloor = 25f;

                    float distanceToFront = GetDistanceToNearestEnemySettlement(_clanArmy.LeaderParty, warFaction);

                    if (distanceToFront > farDistanceThreshold && _clanArmy.Cohesion < emergencyCohesionFloor)
                    {
                        _clanArmy.Cohesion = emergencyCohesionFloor;

                    }
                }




                if (_clanArmy?.LeaderParty != null && _clanArmy.LeaderParty.MapEvent == null)
                {
                    var target = _clanArmy.LeaderParty.ShortTermTargetParty;
                    if (target != null)
                    {
                        var nearbyFriendlies = MobileParty.All
                            .Where(p => p != null &&
                                p.IsActive &&
                                p.IsLordParty &&
                                p.MapFaction == warFaction &&
                                p != _clanArmy.LeaderParty &&
                                p.Army == null &&
                                p.MapEvent == null &&
                                p.BesiegerCamp == null &&
                                p.CurrentSettlement == null &&
                                p.Position.Distance(_clanArmy.LeaderParty.Position) < 10f &&
                                !p.IsMainParty)
                            .ToList();

                        foreach (var p in nearbyFriendlies)
                        {
                            try
                            {
                                if (!IsPartyActionReady(p)) continue;

                                // Navigation follows THIS party, not the player.
                                //
                                // Do NOT gate this on Settlement.CurrentSettlement.HasPort:
                                // that static is the PLAYER's settlement, is null on the world
                                // map, and has nothing to do with how another lord's party
                                // should travel. It is the same trap that broke line 163.
                                //
                                // Only order a sea approach if the party actually has ships.
                                // A shipless party told to move Naval either ignores it or
                                // wedges its AI, and NavalDLC's renderer is unhappy enough
                                // with under-built fleets already.
                                bool canSail = p.Ships != null && p.Ships.Count > 0;

                                OrderEngage(
                                    p, target,
                                    canSail
                                        ? MobileParty.NavigationType.Naval
                                        : MobileParty.NavigationType.Default,
                                    true);
                            }
                            catch { }
                        }
                    }
                }
                // Re-evaluate orders hourly: a target can die mid-day (the city
                // falls, an army disperses) and waiting for the next daily tick
                // left the army standing idle for up to 24 game-hours.
                // CanIssueOrder's backoff already prevents order spam.
                if (_clanArmy != null && _clanArmy.LeaderParty != null && _clanArmy.LeaderParty.IsActive
                    && ArmyCanActNow())
                {
                    PushArmyToAction();
                }

            }
            catch (Exception e)
            {
                ModLogger.LogError("OnHourlyTick", e);
            }
        }

        internal bool _warJustDeclared = false;
        internal int _warDelayCounter = 0;


        // ===== REPLACE OnWarDeclared() WITH THIS =====
        private void OnWarDeclared(IFaction f1, IFaction f2, DeclareWarAction.DeclareWarDetail detail)
        {
            try
            {
                if (!IsPlayerReady()) return;
                var kingdom = Clan.PlayerClan?.Kingdom;
                if (kingdom == null) return;
                if (f1 != kingdom && f2 != kingdom) return;

                _armyDeployed = false;
                _warJustDeclared = true;
                _warDelayCounter = 0;
                _firstArmyFormed = false; // ← NEW: no army exists yet for this war

            }
            catch (Exception e)
            {
                ModLogger.LogError("OnWarDeclared", e);
            }
        }

        private void OnPeaceMade(IFaction f1, IFaction f2, MakePeaceAction.MakePeaceDetail detail)
        {
            try
            {
                var kingdom = Clan.PlayerClan?.Kingdom;
                if (kingdom == null) return;
                if (f1 != kingdom && f2 != kingdom) return;

                // Peace with ONE faction must not disband the army while another war
                // is still running — keep it for the remaining wars.
                var peaceWith = f1 == kingdom ? f2 : f1;
                bool stillAtWar = Kingdom.All.Any(k =>
                        k != kingdom && k != peaceWith &&
                        FactionManager.IsAtWarAgainstFaction(kingdom, k))
                    // Independent clans (rebellions, landless factions) are not
                    // kingdoms — peace with the last kingdom must not disband an
                    // army that is still fighting them.
                    || Clan.All.Any(c =>
                        c != null && c.Kingdom == null && c != peaceWith &&
                        FactionManager.IsAtWarAgainstFaction(kingdom, c));
                if (stillAtWar) return;

                if (IsPlayerInArmy())
                {
                    _clanArmy = null;
                    _armyDeployed = false;
                    // Don't leak siege orders / rest state into the next army.
                    _playerChosenSiegeTargets.Clear();
                    ResetRestState();
                    _lastOrders.Clear();
                    return;
                }
                _retryDayCounter = 0;
                _warJustDeclared = false;
                _warDelayCounter = 0;
                _armyWaitDays = 0;
                DissolveArmy();
            }
            catch (Exception e)
            {
                ModLogger.LogError("onpeacenade", e);  // ← NEW

            }
        }

        private bool _shouldRetryArmy = false;

        private void OnArmyDispersed(Army army, Army.ArmyDispersionReason reason, bool isPlayersArmy)
        {
            try
            {
                if (army == null) return;
                if (army != _clanArmy) return;
                if (army.LeaderParty?.LeaderHero?.Clan != Clan.PlayerClan) return;

                var playerClan = Clan.PlayerClan;
                bool isAtWar = playerClan?.Kingdom != null &&
                    Kingdom.All.Any(k => k != playerClan.Kingdom && FactionManager.IsAtWarAgainstFaction(playerClan.Kingdom, k));

                if (isAtWar && _firstArmyFormed)
                {
                    _dissolveCooldownDays = MBRandom.RandomInt(0, 2);
                }

                _clanArmy = null;
                ResetRestState();
                _armyDeployed = false;
                // A re-formed army must not inherit the old army's siege orders.
                _playerChosenSiegeTargets.Clear();
                _shouldRetryArmy = true;
                _lastOrders.Clear();
            }
            catch (Exception e)
            {
                ModLogger.LogError("OnArmyDispersed", e);
            }
        }
        private int _retryDayCounter = 0;
        private void OnDailyTick()
        {
            try
            {

                if (!IsPlayerReady()) return;


                if (!_startupWarChecked)
                {
                    _startupWarChecked = true;
                    var kingdom = Clan.PlayerClan?.Kingdom;
                    if (kingdom != null)
                    {
                        bool alreadyAtWar = Kingdom.All.Any(k =>
                            k != kingdom && FactionManager.IsAtWarAgainstFaction(kingdom, k));

                        if (alreadyAtWar && !_armyDeployed)
                        {
                            _warJustDeclared = false;
                            TryDeployArmy();
                        }
                    }
                }




                // Validate army reference every day
                if (_clanArmy != null)
                {
                    if (_clanArmy.LeaderParty == null ||
                        !_clanArmy.LeaderParty.IsActive ||
                        _clanArmy.LeaderParty.LeaderHero == null ||
                        !_clanArmy.LeaderParty.LeaderHero.IsAlive ||
                        _clanArmy.LeaderParty.LeaderHero.Clan != Clan.PlayerClan ||
                        _clanArmy.Kingdom == null  // army lost kingdom reference
                        ) // army no longer registered
                    {
                        _clanArmy = null;
                        _armyDeployed = false;
                        // Reset army-scoped state so a future army does not inherit
                        // this one's siege targets or rest destination.
                        _playerChosenSiegeTargets.Clear();
                        ResetRestState();
                    }
                }


                // ← NEW: Handle delayed war army deployment
                if (_warJustDeclared)
                {
                    _warDelayCounter++;
                    if (_warDelayCounter >= Settings.WarDelayDays)  // after the configured delay (0 = deploy at the next daily tick)
                    {
                        _warJustDeclared = false;
                        _warDelayCounter = 0;
                        TryDeployArmy();
                    }
                }

                _dayCounter++;
                if (_dayCounter < CheckIntervalDays) return;
                _dayCounter = 0;

                MaintainArmyCohesion();
                PruneOrderMemory();

                // Don't deploy here if war was just declared
                if (!_warJustDeclared)
                {
                    TryDeployArmy();
                }

                if (_dissolveCooldownDays > 0) _dissolveCooldownDays--;
                if (_createArmyRetryCooldownDays > 0) _createArmyRetryCooldownDays--; // ← NEW
                if (_clanArmy != null)
                {
                    if (_armyWaitDays < Settings.GatherWaitDays)
                    {
                        bool allGathered = _invitedPartiesPending.Count == 0 ||
                            _invitedPartiesPending.All(p =>
                                p == null ||
                                !p.IsActive ||
                                p.Army != _clanArmy ||   // left the army — don't block on it
                                (p.Army == _clanArmy &&
                                 _clanArmy.LeaderParty != null &&
                                 p.Position.Distance(_clanArmy.LeaderParty.Position) < 2f));

                        if (!allGathered)
                        {
                            _armyWaitDays++;
                            return;
                        }


                    }
                }

                PushArmyToAction();




                // Retry system — tries every day with increasing chance
                if (_shouldRetryArmy)
                {
                    if (_clanArmy != null && _clanArmy.LeaderParty != null && _clanArmy.LeaderParty.IsActive)
                    {
                        _shouldRetryArmy = false;
                        _retryDayCounter = 0;
                        return;
                    }

                    _retryDayCounter++;

                    // كل يوم تزيد النسبة — يوم 1: 20%, يوم 2: 40%, يوم 3: 60%, يوم 4+: 80%
                    int chance = Math.Min(_retryDayCounter * 20, 80);
                    int roll = MBRandom.RandomInt(1, 101);


                    if (roll <= chance)
                    {
                        _shouldRetryArmy = false;
                        _retryDayCounter = 0;
                        _armyDeployed = false;
                        TryDeployArmy();
                    }
                    else
                    {
                    }
                }
            }


            catch (Exception e)
            {
                ModLogger.LogError("ondailytick", e);  // ← NEW

            }
        }

        private int _armyWaitDays = 0;
        private bool _startupWarChecked = false; // ADD THIS

        // أضف هذا helper في الكلاس
        private bool IsPartyActionReady(MobileParty party)
        {
            try
            {
                if (party == null) return false;
                if (!party.IsActive) return false;
                if (party.MapEvent != null) return false;
                if (party.SiegeEvent != null) return false;
                if (party.CurrentSettlement != null) return false;
                if (party.BesiegerCamp != null) return false;
                if (party.LeaderHero == null) return false;
                if (!party.LeaderHero.IsAlive) return false;
                if (party.LeaderHero.IsPrisoner) return false;
                return true;
            }
            catch { return false; }
        }

        private float GetSettlementValueScore(Settlement s, MobileParty leaderParty, IFaction warFaction)
        {
            try
            {
                float prosperity = s.Town?.Prosperity ?? 0f;
                float garrisonStrength = SettlementStrength(s);

                bool isBorderTown = false;
                foreach (var other in Settlement.All)
                {
                    if (other == null || other == s) continue;
                    if (!(other.IsTown || other.IsCastle)) continue;
                    if (other.MapFaction != warFaction) continue;
                    if (other.Position.Distance(s.Position) < 12f) { isBorderTown = true; break; }
                }

                float borderBonus = isBorderTown ? 500f : 0f;
                float weakGarrisonBonus = Math.Max(0f, 300f - garrisonStrength);
                return prosperity + borderBonus + weakGarrisonBonus;
            }
            catch { return 0f; }
        }


        private float GetPartyStrengthScore(MobileParty party)
        {
            if (party == null || !party.IsActive) return 0f;
            return GetRosterStrength(party.MemberRoster);
        }
        // يمنح سفن بداية للطرف عندما يكون في ميناء وليس عنده أي سفن.
        // لا يمنحها أثناء الإبحار حتى لا ينقطع الرحلة.

        private void GrantStarterShipsIfNeeded(MobileParty party, MobileParty ownerParty)
        {
            try
            {
                if (party == null || !party.IsActive || party.IsMainParty) return;
                if (party.Ships == null || party.Ships.Count > 0) return;
                if (ownerParty == null) return;

                var port = party.CurrentSettlement;
                if (port == null || !port.HasPort) return;

                var lightHull = MBObjectManager.Instance.GetObject<ShipHull>("northern_light_ship");
                var mediumHull = MBObjectManager.Instance.GetObject<ShipHull>("northern_medium_ship");

                if (lightHull == null || mediumHull == null)
                {

                    return;
                }

                foreach (var hull in new[] { lightHull, mediumHull })
                {
                    var ship = new Ship(hull);
                    ChangeShipOwnerAction.ApplyByMobilePartyCreation(party.Party, ship);
                }

            }
            catch (Exception e)
            {
                ModLogger.LogError("GrantStarterShipsIfNeeded", e);
            }
        }
        private static bool IsModuleEnabled(string moduleId)
        {
            // GetModules returns the list of all loaded modules
            return ModuleHelper.GetModules().Any(m => m.Id == moduleId);
        }
        private ItemObject _foodCheese, _foodFish, _foodWine, _foodGrape;
        private ItemObject FoodCheese
        {
            get { if (_foodCheese == null) _foodCheese = MBObjectManager.Instance?.GetObject<ItemObject>("cheese"); return _foodCheese; }
        }
        private ItemObject FoodFish
        {
            get { if (_foodFish == null) _foodFish = MBObjectManager.Instance?.GetObject<ItemObject>("fish"); return _foodFish; }
        }
        private ItemObject FoodWine
        {
            get { if (_foodWine == null) _foodWine = MBObjectManager.Instance?.GetObject<ItemObject>("wine"); return _foodWine; }
        }
        private ItemObject FoodGrape
        {
            get { if (_foodGrape == null) _foodGrape = MBObjectManager.Instance?.GetObject<ItemObject>("grape"); return _foodGrape; }
        }


        private int _dissolveCooldownDays = 0; // ← NEW field
        private bool IsSameSettlementTarget(MobileParty party, Settlement target)
        {
            return party.TargetSettlement == target;
        }
        private void ShowSiegeTargetSelection(Kingdom kingdom, MobileParty leaderParty,
            float? armyScoreOverride = null, Action onComplete = null)
        {
            try
            {
                if (kingdom == null || leaderParty == null) { onComplete?.Invoke(); return; }
                IFaction warFaction = kingdom;
                float armyScore = armyScoreOverride ?? ArmyStrength(_clanArmy);

                var candidates = Settlement.All
                    .Where(s => s != null &&
                        s.IsFortification &&
                        !s.IsHideout &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                        !s.IsUnderSiege &&
                        armyScore >= SettlementStrength(s) * Settings.SiegeStrengthRatio)
                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                    .ToList();

                if (candidates.Count == 0)
                {
                    ShowModMessage(new TextObject("{=CLANARMY_MSG_NO_REACH}No enemy settlements are within the army's reach yet — it will pick a target once it can."));
                    onComplete?.Invoke();
                    return;
                }

                var elements = candidates.Select(s => new InquiryElement(
                    s,
                    s.Name.ToString() + "  —  " + SettlementTypeLabel(s.IsTown)
                        + (s.OwnerClan != null ? ", " + s.OwnerClan.Name.ToString() : "")
                        + "  " + DistanceLabel((int)Math.Sqrt(s.Position.DistanceSquared(leaderParty.Position))),
                    null
                )).ToList();
                int pickCount = Math.Min(3, candidates.Count);
                string desc = pickCount == 1
                    ? new TextObject("{=CLANARMY_PICK_ONE}Select 1 settlement for the army to besiege.").ToString()
                    : new TextObject("{=CLANARMY_PICK_MANY}Select {COUNT} settlements for the army to besiege.")
                        .SetTextVariable("COUNT", pickCount).ToString();

                MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                    new TextObject("{=CLANARMY_CHOOSE_TARGETS_TITLE}Choose Siege Targets").ToString(),
                    desc,                                   // ← بدل السطر القديم "Select " + pickCount...
                    elements,
                    true,
                    pickCount, pickCount,
                    new TextObject("{=CLANARMY_BTN_CONFIRM}Confirm").ToString(),
                    new TextObject("{=CLANARMY_BTN_CANCEL}Cancel").ToString(),
                    selected =>
                    {
                        try
                        {
                            var chosen = selected?.Select(e => e.Identifier as Settlement)
                                .Where(s => s != null)
                                .ToList();

                            if (chosen == null || chosen.Count == 0) { onComplete?.Invoke(); return; }

                            if (chosen.Count == 1)
                            {
                                FinishTargetSelection(chosen, onComplete);
                                return;
                            }

                            RankPickedTargets(chosen, leaderParty, kingdom, armyScoreOverride, onComplete);
                        }
                        catch (Exception e)
                        {
                            ModLogger.LogError("ShowSiegeTargetSelection_Confirm", e);
                            onComplete?.Invoke();
                        }
                    },
                    cancelled => { onComplete?.Invoke(); }
                ));
            }
            catch (Exception e)
            {
                ModLogger.LogError("ShowSiegeTargetSelection", e);
                onComplete?.Invoke();
            }
        }

        // Ranks the settlements the player already picked in ShowSiegeTargetSelection.
        // Only asks for priority 1 and priority 2 — whatever's left over after those
        // two picks automatically becomes priority 3 with no further popup.
        private void RankPickedTargets(List<Settlement> picked, MobileParty leaderParty,
            Kingdom kingdom, float? armyScoreOverride, Action onComplete)
        {
            try
            {
                AskPriority(picked, new List<Settlement>(), leaderParty, kingdom, armyScoreOverride, onComplete);
            }
            catch (Exception e)
            {
                ModLogger.LogError("RankPickedTargets", e);
                onComplete?.Invoke();
            }
        }
        // Returns true while the target is still worth attacking.
        // multiplier: how much stronger we must be to keep the target.

        private void AskPriority(List<Settlement> remaining, List<Settlement> ranked,
            MobileParty leaderParty, Kingdom kingdom, float? armyScoreOverride, Action onComplete)
        {
            try
            {
                IFaction warFaction = kingdom;
                float armyScore = armyScoreOverride ?? ArmyStrength(_clanArmy);

                float DistanceFromReference(Settlement target)
                {
                    if (ranked.Count > 0)
                        return target.Position.DistanceSquared(ranked[ranked.Count - 1].Position);
                    return target.Position.DistanceSquared(leaderParty.Position);
                }

                var refreshedRemaining = remaining
                    .Where(s => s != null &&
                        s.IsFortification &&
                        !s.IsHideout &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                        !s.IsUnderSiege &&
                        armyScore >= SettlementStrength(s) * Settings.SiegeStrengthRatio)
                    .OrderBy(s => DistanceFromReference(s))
                    .ToList();

                remaining = refreshedRemaining;

                if (remaining.Count <= 1)
                {
                    ranked.AddRange(remaining);
                    FinishTargetSelection(ranked, onComplete);
                    return;
                }

                var elements = remaining.Select(s => new InquiryElement(
                    s,
                    s.Name.ToString() + "  —  " + SettlementTypeLabel(s.IsTown)
                        + (s.OwnerClan != null ? ", " + s.OwnerClan.Name.ToString() : "")
                        + "  " + DistanceLabel((int)Math.Sqrt(DistanceFromReference(s))),
                    null
                )).ToList();

                string title = new TextObject("{=CLANARMY_PRIORITY_TITLE}Set Priority {N}")
                    .SetTextVariable("N", ranked.Count + 1).ToString();

                string desc = ranked.Count == 0
                    ? new TextObject("{=CLANARMY_PRIORITY_FIRST}Which of these should the army besiege first?").ToString()
                    : new TextObject("{=CLANARMY_PRIORITY_NEXT}Which of these should the army besiege next?").ToString();

                MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                    title,
                    desc,
                    elements,
                    true,
                    1, 1,
                    new TextObject("{=CLANARMY_BTN_SELECT}Select").ToString(), "",
                    selected =>
                    {
                        var pick = selected?.FirstOrDefault()?.Identifier as Settlement;
                        if (pick == null) { ranked.AddRange(remaining); FinishTargetSelection(ranked, onComplete); return; }

                        ranked.Add(pick);
                        remaining.Remove(pick);

                        AskPriority(remaining, ranked, leaderParty, kingdom, armyScoreOverride, onComplete);
                    },
                    cancelled => { ranked.AddRange(remaining); FinishTargetSelection(ranked, onComplete); }
                ));
            }
            catch (Exception e)
            {
                ModLogger.LogError("AskPriority", e);
                ranked.AddRange(remaining);
                FinishTargetSelection(ranked, onComplete);
            }
        }

        private List<Settlement> _playerChosenSiegeTargets = new List<Settlement>();
        private void FinishTargetSelection(List<Settlement> chosen, Action onComplete)
        {
            if (chosen != null && chosen.Count > 0)
            {
                _playerChosenSiegeTargets = chosen;
                var names = string.Join(" → ", chosen.Select(s => s.Name.ToString()));
                ShowModMessage(new TextObject("{=CLANARMY_MSG_ORDERS_PRIORITY}Orders given — priority: {NAMES}").SetTextVariable("NAMES", names));
            }
            onComplete?.Invoke();
        }
        private bool _awaitingManualTargets = false;
        private double _manualTargetingStartHours = 0;
        private double _noDisbandUntilHours = 0;

        private bool IsAwaitingManualTargets()
        {
            if (!_awaitingManualTargets) return false;
            // أمان: لو النافذة انقفلت بدون callback لا يعلق الجيش للأبد
            if (CampaignTime.Now.ToHours - _manualTargetingStartHours > 24.0)
            {
                _awaitingManualTargets = false;
                ResumeTimeAfterArmyPrompt();
                return false;
            }
            return true;
        }

        private bool CanDisbandForWeakness()
        {
            return CampaignTime.Now.ToHours >= _noDisbandUntilHours;
        }

        private void OnManualTargetingFinished()
        {
            _awaitingManualTargets = false;
            ResumeTimeAfterArmyPrompt();

            if (_playerChosenSiegeTargets == null || _playerChosenSiegeTargets.Count == 0)
            {
                ShowModMessage(new TextObject("{=CLANARMY_MSG_NO_TARGETS}No targets chosen — the army will choose its own targets."));
            }
        }
        private MobileParty.NavigationType GetNavTypeFor(MobileParty leader, Settlement target, IFaction warFaction)
        {
            if (!IsModuleEnabled("NavalDLC")) return MobileParty.NavigationType.Default;
            if (leader == null || target == null) return MobileParty.NavigationType.Default;

            // في البحر: البحري مباشرة
            if (leader.IsCurrentlyAtSea) return MobileParty.NavigationType.Naval;

            // المسافة البرية: خط مستقيم من القائد إلى الهدف
            float landDistance = leader.Position.Distance(target.Position);

            // المسافة البحرية: القائد -> أقرب ميناء صديق -> الهدف
            var port = GetNearestFriendlyPort(warFaction, leader);
            if (port == null) return MobileParty.NavigationType.Default;

            float seaDistance = leader.Position.Distance(port.Position) + port.Position.Distance(target.Position);

            // البحر أقصر بوضوح (هامش 10%) يستخدم البحر، وإلا البر
            return seaDistance < landDistance * 0.9f
                ? MobileParty.NavigationType.Naval
                : MobileParty.NavigationType.Default;
        }
        private float GetRosterStrength(TroopRoster roster)
        {
            if (roster == null) return 0f;
            float score = 0f;
            for (int i = 0; i < roster.Count; i++)
            {
                var element = roster.GetElementCopyAtIndex(i);
                if (element.Character == null) continue;
                int alive = element.Number - element.WoundedNumber;
                if (alive <= 0) continue;
                int tier = element.Character.Tier;
                float weight = tier >= 4 ? tier * 2f : tier * 1f;
                score += alive * weight;
            }
            return score;
        }
        // ── Tick cache ──

        // Item 21: read the NavalDLC flag once instead of every tick
        private const float JoinSiegeRatio = 2.0f;   // our strength must be at least 2x the enemy's
        private const float SiegeReliefRadius = 15f;

        private bool CanSafelyJoinSiege(Settlement siegeTarget, MobileParty besiegerLeader, float ourScore, IFaction warFaction)
        {
            if (siegeTarget == null || besiegerLeader == null) return false;

            // ── Our side: our army + the friendly army already besieging ──
            float alliedScore = ourScore;

            // لا نحسب جيشنا مرتين إذا كان الحزب المحاصِر هو نفس جيشنا
            if (besiegerLeader.Army != null && besiegerLeader.Army != _clanArmy)
                alliedScore += ArmyStrength(besiegerLeader.Army);
            else if (besiegerLeader.Army == null)
                alliedScore += PartyStrength(besiegerLeader);

            // ── Enemy side: garrison and walls ──
            float enemyScore = SettlementStrength(siegeTarget);

            // ── Enemy relief armies near the settlement ──
            foreach (var p in _cachedEnemyParties)
            {
                if (p == null || !p.IsActive || p.Army == null) continue;
                if (p.Army.LeaderParty != p) continue;                 // count each army once
                if (p.MapFaction == null) continue;
                if (!FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction)) continue;
                if (p.Position.Distance(siegeTarget.Position) > SiegeReliefRadius) continue;

                enemyScore += ArmyStrength(p.Army);
            }

            return alliedScore >= enemyScore * JoinSiegeRatio;
        }

        private static MobileParty.NavigationType GetNavType(MobileParty p)
        {
            return (p != null && p.IsCurrentlyAtSea) ? MobileParty.NavigationType.Naval : MobileParty.NavigationType.Default;
        }

        // ── Siege target committed by section 4: kept while still valid so the army ──
        // does not flip-flop between fiefs when validity/scores change day to day.
        private Settlement _committedSiegeTarget = null;
        // Port chosen for the current naval trip — shared by every port helper so the
        // army never hops between different ports mid-route.
        private Settlement _committedPort = null;
        // Player-appointed marshal (Marshal system mode) — his party leads the army.
        private Hero _marshalHero = null;
        // Single instance for the marshal conversation (registered by SubModule).
        public static PlayerClanArmyBehavior Instance { get; set; }

        private readonly List<MobileParty> _cachedEnemyParties = new List<MobileParty>();
        private readonly List<Settlement> _cachedEnemySettlements = new List<Settlement>();
        private readonly List<Settlement> _cachedNaturalSettlements = new List<Settlement>();



        private readonly List<MobileParty> _cachedOwnParties = new List<MobileParty>();           // تابعة لمملكتنا
        private readonly List<Settlement> _cachedOwnSettlements = new List<Settlement>();         // مستوطنات مملكتنا
        private readonly List<Settlement> _cachedFriendlySettlements = new List<Settlement>();    // ليست في حرب معنا (تشمل مملكتنا)

        private void RefreshEnemyCache(IFaction warFaction)
        {
            _cachedEnemyParties.Clear();
            _cachedOwnParties.Clear();
            _cachedEnemySettlements.Clear();
            _cachedOwnSettlements.Clear();
            _cachedFriendlySettlements.Clear();
            if (warFaction == null) return;

            foreach (var p in MobileParty.All)
            {
                if (p == null || !p.IsActive || p.IsMainParty) continue;
                var f = p.MapFaction;
                if (f == null) continue;

                if (FactionManager.IsAtWarAgainstFaction(warFaction, f)) _cachedEnemyParties.Add(p);
                if (f == warFaction) _cachedOwnParties.Add(p);
            }

            foreach (var s in Settlement.All)
            {
                if (s == null || s.IsHideout) continue;
                var f = s.MapFaction;
                if (f == null) continue;

                if (FactionManager.IsAtWarAgainstFaction(warFaction, f))
                {
                    _cachedEnemySettlements.Add(s);
                }
                else
                {
                    _cachedFriendlySettlements.Add(s);
                    if (f == warFaction) _cachedOwnSettlements.Add(s);
                }
            }
        }

        private bool TryHandleThreat(MobileParty leaderParty, IFaction warFaction,
    List<MobileParty> allParties, List<Settlement> allSettlements, float armyScore)
        {
            if (!ShouldRunThreatCheck())
            {
                return false;
            }

            const float detectionRadius = 10f;
            const float minSafetyRadius = 10f;
            const float minDistanceFromPursuer = 20f;
            const float allyRallyRadius = 8f;

            bool IsActuallyChasingUs(MobileParty p)
            {
                if (p.ShortTermTargetParty == leaderParty) return true;
                if (p.TargetParty == leaderParty) return true;
                return false;
            }

            bool IsPartyCommittedElsewhere(MobileParty p)
            {
                if (p == null) return false;
                if (p.BesiegerCamp != null) return true;
                if (p.Army?.LeaderParty?.BesiegerCamp != null) return true;
                if (p.TargetSettlement != null &&
                    p.TargetSettlement.IsVillage &&
                    p.TargetSettlement.IsUnderRaid)
                    return true;
                if (p.IsCurrentlyAtSea && p.SiegeEvent != null) return true;
                return false;
            }

            var pursuingHostiles = allParties
                .Where(p => p != null &&
                    p.IsActive &&
                    p != leaderParty &&
                    p.MapFaction != null &&
                    FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                    p.MapEvent == null &&
                    p.Position.Distance(leaderParty.Position) < detectionRadius &&
                    !IsPartyCommittedElsewhere(p) &&
                    IsActuallyChasingUs(p))
                .ToList();

            if (pursuingHostiles.Count == 0)
            {
                return false;
            }

            var evaluatedThreats = new List<(MobileParty representative, Army army, float strength)>();
            var seenArmies = new HashSet<Army>();

            foreach (var p in pursuingHostiles)
            {
                if (p.Army != null)
                {
                    if (seenArmies.Add(p.Army))
                        evaluatedThreats.Add((p, p.Army, ArmyStrength(p.Army)));
                }
                else
                {
                    evaluatedThreats.Add((p, null, PartyStrength(p)));
                }
            }

            var worstThreat = evaluatedThreats
                .OrderByDescending(t => t.strength)
                .FirstOrDefault();

            if (worstThreat.representative == null || worstThreat.strength <= armyScore)
            {
                return false;
            }

            float ourScoreWithAllies = armyScore;

            var nearbyAllyParties = _cachedOwnParties
                .Where(p => p != null &&
                    p.IsActive &&
                    p.MapFaction == warFaction &&
                    !p.IsMainParty &&
                    p.Army == null &&
                    !p.IsCaravan &&
                    !p.IsVillager &&
                    p != leaderParty &&
                    p.MapEvent == null &&
                    p.Position.Distance(leaderParty.Position) < 8f)
                .ToList();

            foreach (var ally in nearbyAllyParties)
                ourScoreWithAllies += PartyStrength(ally);

            var nearbyAllyArmies = _cachedOwnParties
                .Where(p => p != null &&
                    p.IsActive &&
                    p.Army != null &&
                    p.Army != _clanArmy &&
                    p.Army.LeaderParty == p &&
                    p.MapFaction == warFaction &&
                    p.MapEvent == null &&
                    (p.Position.Distance(leaderParty.Position) < allyRallyRadius ||
                     p.Position.Distance(worstThreat.representative.Position) < allyRallyRadius))
                .Select(p => p.Army)
                .Distinct()
                .ToList();

            foreach (var allyArmy in nearbyAllyArmies)
                ourScoreWithAllies += ArmyStrength(allyArmy);

            // Stand and fight if we're stronger with allies
            if (ourScoreWithAllies > worstThreat.strength)
            {
                foreach (var allyArmy in nearbyAllyArmies)
                {
                    if (allyArmy?.LeaderParty == null || !allyArmy.LeaderParty.IsActive) continue;
                    if (allyArmy.LeaderParty.MapEvent != null) continue;

                    try
                    {
                        OrderEngage(
                            allyArmy.LeaderParty,
                            worstThreat.representative,
                            GetNavType(allyArmy.LeaderParty),
                            true);
                    }
                    catch (Exception e)
                    {
                        ModLogger.LogError("RallyAllyArmyToFight", e);
                    }
                }

                OrderEngage(
                    leaderParty,
                    worstThreat.representative,
                    GetNavType(leaderParty),
                    true);

                ModLogger.Log("Combined with allies, turning to fight (" +
                    ourScoreWithAllies + " vs " + worstThreat.strength + ").");
                return true;
            }

            // Not strong enough even with allies: flee
            var safeSettlement = _cachedFriendlySettlements
                .Where(s => s != null && (s.IsTown || s.IsCastle) && s.MapFaction != null &&
                    !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                    !allParties.Any(ep => ep != null && ep.IsActive && ep.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, ep.MapFaction) &&
                        ep.Position.Distance(s.Position) < minSafetyRadius) &&
                    s.Position.Distance(worstThreat.representative.Position) >= minDistanceFromPursuer)
                .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                .FirstOrDefault();

            if (safeSettlement == null)
            {
                safeSettlement = _cachedFriendlySettlements
                    .Where(s => s != null && (s.IsTown || s.IsCastle) && s.MapFaction != null &&
                        !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction))
                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                    .FirstOrDefault();
            }

            if (safeSettlement != null && IsPartyActionReady(leaderParty))
            {
                OrderVisit(
                    leaderParty, safeSettlement, GetNavType(leaderParty), false, false);

                ModLogger.Log("Fleeing toward " + safeSettlement.Name +
                    " (" + armyScore + " vs " + worstThreat.strength + ").");
            }

            return true;
        }

        private sealed class OrderState
        {
            public AiBehavior Behavior;
            public object Target;
            public MobileParty.NavigationType Nav;
            public double IssuedAt;
            public double NextAllowedAt;
            public int Attempts;
            public float LastDist = -1f;
            public double LastDistAt;
        }
        private readonly Dictionary<MobileParty, OrderState> _lastOrders = new Dictionary<MobileParty, OrderState>();
        private readonly Dictionary<MobileParty, double> _lastIssueAny = new Dictionary<MobileParty, double>();

        private const double LeaderReissueHours = 1.0;     // أقل مدة قبل إعادة نفس أمر القائد (إذا لم يُنفَّذ)
        private const double PartyReissueHours = 3.0;      // نفس الشيء لباقي الأطراف
        private const double MaxBackoffHours = 24.0;       // أقصى تراجع
        private const double PartyOrderGapHours = 1.0;     // أمر جديد واحد لكل طرف في الساعة
        private const int MaxNonLeaderOrdersPerHour = 10;  // ميزانية الأطراف غير القائد
        private const double StuckCheckHours = 24.0;       // كل كم ساعة نفحص هل القائد عالق
        private const float StuckMinProgress = 2f;         // أقل تقدم مطلوب (وحدات خريطة) خلال المدة

        private int _budgetHour = -1;
        private int _budgetUsed = 0;

        private static double MaxOrderAgeHours(AiBehavior b)
        {
            switch (b)
            {
                case AiBehavior.EngageParty: return 6.0;
                case AiBehavior.GoToSettlement: return 72.0;
                case AiBehavior.RaidSettlement: return 48.0;
                case AiBehavior.BesiegeSettlement: return 240.0;   // 10 أيام
                default: return 24.0;
            }
        }

        private bool IsLeaderParty(MobileParty p)
        {
            return _clanArmy != null && p != null && p == _clanArmy.LeaderParty;
        }

        private static bool SameOrder(OrderState st, AiBehavior b, object target, MobileParty.NavigationType nav)
        {
            return st != null && st.Behavior == b && st.Nav == nav && ReferenceEquals(st.Target, target);
        }

        // هل الطرف ينفذ هذا الأمر فعلاً الآن؟ (من حالة اللعبة نفسها)
        private bool IsExecuting(MobileParty p, AiBehavior b, object target)
        {
            if (p == null || target == null) return false;
            if (p.DefaultBehavior != b) return false;

            var s = target as Settlement;
            if (s != null)
            {
                if (b == AiBehavior.BesiegeSettlement)
                    return p.BesiegedSettlement == s || p.TargetSettlement == s;
                return p.TargetSettlement == s;
            }

            var t = target as MobileParty;
            return t != null && p.TargetParty == t;
        }

        // هل الهدف ما زال صالحاً؟ (سقطت القلعة؟ صارت حليفة؟ مات الهدف؟ ...)
        private bool IsTargetStillValid(MobileParty p, AiBehavior b, object target, IFaction warFaction)
        {
            if (p == null || !p.IsActive || target == null) return false;

            var t = target as MobileParty;
            if (t != null)
            {
                if (!t.IsActive || t.CurrentSettlement != null) return false;
                // Must still be an enemy: after peace the committed-order check would
                // otherwise keep the army chasing a now-friendly party until the
                // engage order ages out.
                return t.MapFaction != null &&
                    FactionManager.IsAtWarAgainstFaction(warFaction, t.MapFaction);
            }

            var s = target as Settlement;
            if (s == null || s.MapFaction == null) return false;

            bool atWar = FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction);

            switch (b)
            {
                case AiBehavior.BesiegeSettlement:
                    if (!atWar) return false;
                    break;
                case AiBehavior.RaidSettlement:
                    if (!atWar) return false;
                    if (s.Village != null && s.Village.VillageState == Village.VillageStates.Looted) return false;
                    break;
                case AiBehavior.GoToSettlement:
                    if (p.CurrentSettlement == s) return false;   // وصلنا
                    if (atWar || s.IsUnderSiege) return false;    // صارت خطرة
                    break;
            }
            return true;
        }

        // هل نسمح بإصدار هذا الأمر الآن؟
        private bool CanIssueOrder(MobileParty p, AiBehavior b, object target,
            MobileParty.NavigationType nav, bool urgent)
        {
            if (p == null || !p.IsActive || target == null) return false;

            double now = CampaignTime.Now.ToHours;
            bool isLeader = IsLeaderParty(p);

            OrderState rec;
            bool hasRec = _lastOrders.TryGetValue(p, out rec);
            bool same = hasRec && SameOrder(rec, b, target, nav);

            // 1) الطرف ينفذه فعلاً → لا شيء نفعله، والتراجع يُصفَّر
            if (IsExecuting(p, b, target))
            {
                if (same) rec.Attempts = 0;
                return false;
            }

            // 2) أصدرنا نفس الأمر قبل قليل ولم يُنفَّذ (الـ AI يلغيه) → تراجع تدريجي
            if (same && now < rec.NextAllowedAt) return false;

            if (!urgent)
            {
                // 3) أمر جديد واحد لكل طرف في الساعة
                double lastAny;
                if (_lastIssueAny.TryGetValue(p, out lastAny) && now - lastAny < PartyOrderGapHours)
                    return false;

                // 4) ميزانية الساعة للأطراف غير القائد
                if (!isLeader)
                {
                    int hour = (int)now;
                    if (hour != _budgetHour) { _budgetHour = hour; _budgetUsed = 0; }
                    if (_budgetUsed >= MaxNonLeaderOrdersPerHour) return false;
                    _budgetUsed++;
                }
            }
            return true;
        }

        private void MarkOrderIssued(MobileParty p, AiBehavior b, object target, MobileParty.NavigationType nav)
        {
            double now = CampaignTime.Now.ToHours;
            double baseGap = IsLeaderParty(p) ? LeaderReissueHours : PartyReissueHours;

            OrderState rec;
            if (_lastOrders.TryGetValue(p, out rec) && SameOrder(rec, b, target, nav))
            {
                rec.Attempts++;
                rec.IssuedAt = now;
                rec.NextAllowedAt = now + Math.Min(baseGap * Math.Pow(2.0, rec.Attempts - 1), MaxBackoffHours);
            }
            else
            {
                _lastOrders[p] = new OrderState
                {
                    Behavior = b,
                    Target = target,
                    Nav = nav,
                    IssuedAt = now,
                    NextAllowedAt = now + baseGap,
                    Attempts = 1,
                    LastDist = -1f,
                    LastDistAt = now
                };
            }
            _lastIssueAny[p] = now;
        }

        // True when the §4 section (besiege the nearest weak enemy fortification)
        // has a valid candidate right now — same rules as the section itself, used
        // to decide that a siege must interrupt a committed chase.
        private bool HasBesiegeableTarget(MobileParty leader, IFaction warFaction)
        {
            if (_clanArmy == null || leader == null) return false;
            if (_clanArmy.Parties.Count <= 1) return false;   // §4's lone-leader rule
            float armyScore = ArmyStrength(_clanArmy);
            return Settlement.All.Any(s => s != null &&
                s.IsFortification &&
                !s.IsHideout &&
                s.MapFaction != null &&
                FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                !s.IsUnderSiege &&
                armyScore >= SettlementStrength(s) * Settings.SiegeStrengthRatio);
        }

        // القائد عنده أمر ساري يجب عدم إعادة التخطيط فوقه؟ (يُستعمل في PushArmyToAction)
        // يرجع true فقط إذا: الأمر ما زال صالحاً + اللعبة تؤكد أن القائد ينفذه + ليس عالقاً.
        private bool HasCommittedOrder(MobileParty leader, IFaction warFaction)
        {
            OrderState rec;
            if (leader == null || !_lastOrders.TryGetValue(leader, out rec)) return false;

            double now = CampaignTime.Now.ToHours;

            // انتهت صلاحيته (قديم جداً أو الهدف لم يعد صالحاً) → احذفه
            if (now - rec.IssuedAt > MaxOrderAgeHours(rec.Behavior) ||
                !IsTargetStillValid(leader, rec.Behavior, rec.Target, warFaction))
            {
                _lastOrders.Remove(leader);
                return false;
            }

            // اللعبة لا تؤكد أن القائد ينفذه → اسمح بإعادة التخطيط (CanIssueOrder يمنع التكرار المكثف)
            if (!IsExecuting(leader, rec.Behavior, rec.Target)) return false;

            // أمر اللاعب (الأهداف المختارة) له الأولوية
            if (_playerChosenSiegeTargets.Count > 0 &&
                !ReferenceEquals(rec.Target, _playerChosenSiegeTargets[0]))
                return false;

            // كشف التعليق: لا تقدم نحو الهدف خلال StuckCheckHours (وليس في حصار فعلي)
            float dist = -1f;
            var s = rec.Target as Settlement;
            var t = rec.Target as MobileParty;
            if (s != null) dist = leader.Position.Distance(s.Position);
            else if (t != null) dist = leader.Position.Distance(t.Position);

            if (dist >= 0f && leader.BesiegerCamp == null)
            {
                if (rec.LastDist < 0f)
                {
                    rec.LastDist = dist;
                    rec.LastDistAt = now;
                }
                else if (now - rec.LastDistAt >= StuckCheckHours)
                {
                    bool stuck = dist > rec.LastDist - StuckMinProgress;
                    rec.LastDist = dist;
                    rec.LastDistAt = now;
                    if (stuck) return false;   // عالق: اسمح بإعادة التخطيط
                }
            }
            // "Besiege beats chase": while committed to an Engage order, a valid
            // siege target always wins — drop the commit so the sections below
            // (relief → join siege → own siege) re-plan on this same tick.
            if (rec.Behavior == AiBehavior.EngageParty && HasBesiegeableTarget(leader, warFaction))
            {
                _lastOrders.Remove(leader);
                return false;
            }
            return true;
        }

        // ── الأوامر (نفس التواقيع القديمة + urgent اختيارية في الآخر) ──
        private void OrderBesiege(MobileParty p, Settlement target, MobileParty.NavigationType nav, bool x, bool urgent = false)
        {
            if (!CanIssueOrder(p, AiBehavior.BesiegeSettlement, target, nav, urgent)) return;
            SetPartyAiAction.GetActionForBesiegingSettlement(p, target, nav, x);
            MarkOrderIssued(p, AiBehavior.BesiegeSettlement, target, nav);
        }

        private void OrderEngage(MobileParty p, MobileParty target, MobileParty.NavigationType nav, bool x, bool urgent = false)
        {
            if (!CanIssueOrder(p, AiBehavior.EngageParty, target, nav, urgent)) return;
            SetPartyAiAction.GetActionForEngagingParty(p, target, nav, x);
            MarkOrderIssued(p, AiBehavior.EngageParty, target, nav);
        }

        private void OrderVisit(MobileParty p, Settlement target, MobileParty.NavigationType nav, bool a, bool b, bool urgent = false)
        {
            if (!CanIssueOrder(p, AiBehavior.GoToSettlement, target, nav, urgent)) return;
            SetPartyAiAction.GetActionForVisitingSettlement(p, target, nav, a, b);
            MarkOrderIssued(p, AiBehavior.GoToSettlement, target, nav);
        }

        private void OrderRaid(MobileParty p, Settlement target, MobileParty.NavigationType nav, bool a, bool b, bool urgent = false)
        {
            if (!CanIssueOrder(p, AiBehavior.RaidSettlement, target, nav, urgent)) return;
            SetPartyAiAction.GetActionForRaidingSettlement(p, target, nav, a, b);
            MarkOrderIssued(p, AiBehavior.RaidSettlement, target, nav);
        }

        private void PruneOrderMemory()
        {
            double now = CampaignTime.Now.ToHours;

            var dead = new List<MobileParty>();
            foreach (var kv in _lastOrders)
                if (kv.Key == null || !kv.Key.IsActive || now - kv.Value.IssuedAt > 96.0) dead.Add(kv.Key);
            foreach (var d in dead) _lastOrders.Remove(d);

            var deadIssue = new List<MobileParty>();
            foreach (var kv in _lastIssueAny)
                if (kv.Key == null || !kv.Key.IsActive || now - kv.Value > 48.0) deadIssue.Add(kv.Key);
            foreach (var d in deadIssue) _lastIssueAny.Remove(d);
        }


        private Settlement _baselineSettlement;
        private HashSet<MobileParty> _baselineInside = new HashSet<MobileParty>();
        private void PushArmyToAction()
        {
            try
            {
                if (_clanArmy == null || _clanArmy.LeaderParty == null || !_clanArmy.LeaderParty.IsActive) return;
                ClearStrengthCache();
                RefreshEnemyCache(Clan.PlayerClan?.Kingdom != null ? (IFaction)Clan.PlayerClan.Kingdom : Clan.PlayerClan);
                EnsureCorrectArmyLeader();   // ← add this line

                var leaderParty = _clanArmy.LeaderParty;
                var allParties = _cachedEnemyParties;
                var allSettlements = _cachedEnemySettlements;
                var naturalSettelments = _cachedFriendlySettlements;
                var playerClan = Clan.PlayerClan;

                IFaction warFaction = playerClan.Kingdom != null ? (IFaction)playerClan.Kingdom : playerClan;

                bool isSoloLeader = _clanArmy.Parties.Count <= 1;
                if (leaderParty.LeaderHero == null || leaderParty.LeaderHero.Clan != playerClan)
                {
                    return;
                }
                if (IsAwaitingManualTargets()) return;


                // ── LEADER INSIDE A SETTLEMENT ────────────────────────────────────────
                if (leaderParty.CurrentSettlement != null)
                {
                    var s = leaderParty.CurrentSettlement;

                    if (s.IsUnderSiege || leaderParty.SiegeEvent != null)
                    {
                        var besiegerParty = s.SiegeEvent?.BesiegerCamp?.LeaderParty;

                        bool besiegedByNonEnemy = besiegerParty != null &&
                            besiegerParty.MapFaction != null &&
                            !FactionManager.IsAtWarAgainstFaction(warFaction, besiegerParty.MapFaction);

                        // Besieged by an enemy (or unknown): keep the existing behavior
                        if (!besiegedByNonEnemy)
                            return;

                        // Besieged by a faction we are not at war with: just leave the settlement, no new target
                        LeaveSettlementAction.ApplyForParty(leaderParty);

                        return;
                    }


                    var currentSettlement = leaderParty.CurrentSettlement;

                    if (currentSettlement.MapFaction == null || FactionManager.IsAtWarAgainstFaction(warFaction, currentSettlement.MapFaction))
                    {
                        return;
                    }

                }
                // ── FOOD CHECK ───────────────────────────────────────────────────────────
                if (leaderParty.Food < 100f)
                {
                    var buyTown = leaderParty.CurrentSettlement;

                    if (buyTown == null || buyTown.Town == null)
                    {
                        // ليس داخل مدينة: اذهب لأقرب مدينة صديقة للشراء
                        var nearestTown = _cachedFriendlySettlements
                            .Where(s => s != null && s.Town != null && s.MapFaction != null &&
                                !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction))
                            .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                            .FirstOrDefault();

                        if (nearestTown != null && IsPartyActionReady(leaderParty) &&
                            leaderParty.TargetSettlement != nearestTown)
                        {
                            OrderVisit(
                                leaderParty, nearestTown, MobileParty.NavigationType.Default, false, false);
                        }
                        return;
                    }
                    else
                    {
                        var town = buyTown.Town;
                        int totalAmount = MBRandom.RandomInt(120, 201);

                        var purchases = new List<(ItemObject item, int qty)>
                        {
                            (DefaultItems.Grain, (int)(totalAmount * 0.70f)),
                            (DefaultItems.Meat,  (int)(totalAmount * 0.30f))
                        };
                        if (leaderParty.Morale <= 50)
                        {
                            purchases.Add((FoodCheese, (int)(totalAmount * 0.45f)));
                            purchases.Add((FoodFish, (int)(totalAmount * 0.40f)));
                            purchases.Add((FoodWine, (int)(totalAmount * 0.50f)));
                            purchases.Add((FoodGrape, (int)(totalAmount * 0.45f)));
                        }

                        int totalCost = 0;
                        foreach (var pur in purchases)
                        {
                            if (pur.item == null) continue;
                            totalCost += pur.qty * town.GetItemPrice(pur.item, leaderParty, false);
                        }

                        if (Hero.MainHero.Gold >= totalCost)
                        {
                            Hero.MainHero.ChangeHeroGold(-totalCost);
                            foreach (var pur in purchases)
                            {
                                if (pur.item != null) leaderParty.ItemRoster.AddToCounts(pur.item, pur.qty);
                            }
                        }
                    }
                }

                // ── ACTIVE SIEGE: check for assault ──────────────────────────────────────
                // ── ACTIVE SIEGE: land or naval ──────────────────────────────────────
                bool isNavalSiege = IsModuleEnabled("NavalDLC")
                    && leaderParty.IsCurrentlyAtSea
                    && leaderParty.SiegeEvent != null; if (leaderParty.BesiegerCamp != null || isNavalSiege)
                {
                    try
                    {
                        var siegeEvent = leaderParty.BesiegerCamp != null
                            ? leaderParty.BesiegerCamp.SiegeEvent
                            : leaderParty.SiegeEvent;

                        if (siegeEvent != null)
                        {
                            var besiegedSettlement = siegeEvent.BesiegedSettlement;
                            float ourScore = GetArmyStrengthScore(_clanArmy);

                            // ── Baseline: who was already inside the besieged settlement when the siege started ──
                            if (besiegedSettlement != null && besiegedSettlement != _baselineSettlement)
                            {
                                _baselineSettlement = besiegedSettlement;
                                _baselineInside = new HashSet<MobileParty>(
                                    allParties.Where(p => p != null && p.CurrentSettlement == besiegedSettlement));
                            }

                            float incomingScore = 0f;
                            bool enemyEntered = false;

                            foreach (var p in allParties)
                            {
                                if (p == null || !p.IsActive || p.MapFaction == null) continue;
                                if (p == leaderParty || p.IsMainParty || p.IsGarrison || p.IsCaravan || p.IsVillager) continue;
                                if (!p.IsLordParty) continue;
                                if (p.MapEvent != null) continue;
                                if (!FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction)) continue;
                                float armyScore1 = p.Army != null ? GetArmyStrengthScore(p.Army) : 0f;
                                bool insideBesieged = besiegedSettlement != null && p.CurrentSettlement == besiegedSettlement;
                                bool atSeaNearBesieged = besiegedSettlement != null && p.IsCurrentlyAtSea &&
                                    p.Position.Distance(besiegedSettlement.Position) < 30f;
                                bool nearLeader = p.Position.Distance(leaderParty.Position) < 30f;

                                if (!insideBesieged && !atSeaNearBesieged && !nearLeader) continue;

                                // An enemy that was NOT inside when the siege started has entered: cancel the siege
                                if (insideBesieged && !_baselineInside.Contains(p) &&
                                    (GetPartyStrengthScore(p) >= ourScore * 0.5f || armyScore1 >= ourScore * 0.5f))
                                {
                                    enemyEntered = true;
                                }

                                // "Incoming" = forces that arrived AFTER the siege started. The
                                // baseline defenders were already here when we began — counting
                                // them would let a small army that joins an ally siege of a strong
                                // city abort it on the very next tick (the garrison alone can
                                // exceed 2x the junior army's score).
                                if (!_baselineInside.Contains(p))
                                    incomingScore += GetPartyStrengthScore(p);
                            }

                            bool mustLeave = enemyEntered || (incomingScore > 0f && incomingScore >= ourScore * 2.0f);

                            if (mustLeave)
                            {
                                var safeSettlement = (allSettlements ?? Enumerable.Empty<Settlement>())
                                    .Concat(naturalSettelments ?? Enumerable.Empty<Settlement>())
                                    .Where(s => s != null &&
                                                s != besiegedSettlement &&
                                                (s.IsTown || s.IsCastle) &&
                                                !s.IsUnderSiege &&
                                                s.MapFaction != null &&
                                                !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction))
                                    .Distinct()
                                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                                    .FirstOrDefault();

                                string siegeName = besiegedSettlement != null ? besiegedSettlement.Name.ToString() : "settlement";
                                if (safeSettlement == null)
                                {
                                    // Nothing to cancel into: every friendly town/castle is unavailable.
                                    // Staying is bad, but lifting with nowhere to go would only make the
                                    // army re-besiege the same target on the next tick (flip-flop).
                                    TaleWorlds.Library.Debug.Print("[PlayerClanArmy] Siege retreat needed at " +
                                        siegeName + " but no safe settlement exists — holding (incoming " + incomingScore + " vs " + ourScore + ").");
                                }
                                else if (!leaderParty.IsActive || leaderParty.MapEvent != null)
                                {
                                    // Mid-battle: leave the lift-and-retreat for a calmer tick.
                                    TaleWorlds.Library.Debug.Print("[PlayerClanArmy] Siege retreat deferred at " +
                                        siegeName + " — leader is in battle (incoming " + incomingScore + " vs " + ourScore + ").");
                                }
                                else
                                {
                                    // A besieging leader fails IsPartyActionReady (BesiegerCamp/SiegeEvent),
                                    // so the old gate made this retreat impossible mid-siege. Lift our own
                                    // siege first, then issue the retreat as an urgent order.
                                    if (leaderParty.BesiegerCamp != null || leaderParty.SiegeEvent != null)
                                    {
                                        try { LiftSiegeAction.GetGameAction(leaderParty); }
                                        catch (Exception liftEx) { ModLogger.LogError("mustleave_liftsiege", liftEx); }
                                    }

                                    OrderVisit(
                                        leaderParty, safeSettlement,
                                        isNavalSiege ? MobileParty.NavigationType.Naval : MobileParty.NavigationType.Default,
                                        false, false, true);

                                    TaleWorlds.Library.Debug.Print("[PlayerClanArmy] Siege cancelled — enemy entered " +
                                        siegeName + ", retreating to " + safeSettlement.Name + " (incoming " + incomingScore + " vs " + ourScore + ").");
                                }
                                return;
                            }

                            // ── Engines + continue the siege (unchanged) ──
                            int builtEngines = siegeEvent.BesiegerCamp != null && siegeEvent.BesiegerCamp.SiegeEngines != null
                                ? siegeEvent.BesiegerCamp.SiegeEngines.DeployedSiegeEngines.Count(e => e != null)
                                : 0;

                            if (builtEngines >= 2 && !IsSameSettlementTarget(leaderParty, besiegedSettlement))
                            {
                                OrderBesiege(
                                    leaderParty,
                                    besiegedSettlement,
                                    isNavalSiege ? MobileParty.NavigationType.Naval : MobileParty.NavigationType.Default,
                                    true);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        ModLogger.LogError("activesiegecheckforassult", e);
                    }
                    return;
                }

                // The siege baseline only means anything while WE are besieging. Clear it
                // as soon as the siege ends so a later re-siege of the same settlement
                // captures a fresh baseline — stale refs would hide fresh enemy entries
                // (and pin dead parties in memory forever).
                if (leaderParty.BesiegerCamp == null && leaderParty.SiegeEvent == null)
                {
                    _baselineSettlement = null;
                    _baselineInside.Clear();
                }

                // ── EARLY EXITS ───────────────────────────────────────────────────────────
                if (leaderParty.SiegeEvent != null) return;
                if (leaderParty.MapEvent != null) return;

                if (leaderParty.ShortTermTargetSettlement != null &&
                    leaderParty.ShortTermTargetSettlement.IsUnderSiege) return;

                float armyScore = ArmyStrength(_clanArmy);
                if (HandleRestPhase(leaderParty, warFaction)) return;
                if (leaderParty.MapEvent == null &&
                TryHandleThreat(leaderParty, warFaction, allParties, allSettlements, armyScore))
                    return;


                if (HasCommittedOrder(leaderParty, warFaction)) return;
                // ── 1. RELIEVE A BESIEGED FRIENDLY SETTLEMENT ────────────────────────────
                var besiegedFriendlySettlement = _cachedOwnSettlements
                    .Where(s => s != null &&
                        s.IsFortification &&
                        s.MapFaction == warFaction &&
                        s.IsUnderSiege &&
                        s.SiegeEvent != null &&
                        s.SiegeEvent.BesiegerCamp != null &&
                        s.SiegeEvent.BesiegerCamp.LeaderParty != null)
                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                    .FirstOrDefault();

                if (besiegedFriendlySettlement != null)
                {
                    var besiegerParty = besiegedFriendlySettlement.SiegeEvent?.BesiegerCamp?.LeaderParty;
                    if (besiegerParty != null && besiegerParty.IsActive)
                    {
                        float enemyScore = 0f;
                        if (besiegerParty.Army != null)
                            enemyScore = ArmyStrength(besiegerParty.Army);
                        else
                            enemyScore = PartyStrength(besiegerParty);

                        // The besieged settlement is FRIENDLY — its garrison fights for us,
                        // so it must never be added to the enemy's strength (the naval copy
                        // of this code already got it right).
                        float ourScore = ArmyStrength(_clanArmy);

                        var nearbyFriendlyParties = _cachedOwnParties
                            .Where(p => p != null &&
                                p.IsActive &&
                                p.MapFaction == warFaction &&
                                !p.IsMainParty &&
                                p.Army == null &&
                                !p.IsCaravan &&
                                !p.IsVillager &&
                                p != leaderParty &&
                                p.MapEvent == null &&
                                p.Position.Distance(besiegedFriendlySettlement.Position) < 60f)
                            .ToList();

                        foreach (var friendly in nearbyFriendlyParties)
                            ourScore += PartyStrength(friendly);

                        if (ourScore >= enemyScore * 2.0f)
                        {
                            OrderEngage(
                                leaderParty,
                                besiegerParty,
                                GetNavType(leaderParty),
                                true);
                            return;
                        }
                    }
                }

                // ── 3. JOIN A NEARBY FRIENDLY SIEGE ──────────────────────────────────────
                var nearbyFriendlySiege = _cachedOwnParties
                    .Where(p => p != null &&
                        p.IsActive &&
                        (p.Army != null || p.IsLordParty) &&
                        p.MapFaction == warFaction &&
                        p != leaderParty &&
                        p.BesiegerCamp != null &&
                        p.BesiegerCamp.SiegeEvent != null &&
                        p.BesiegerCamp.SiegeEvent.BesiegedSettlement != null &&
                        IsFriendlyBesieger(p, warFaction)
                        && p.Position.Distance(leaderParty.Position) < 60f)
                    .OrderBy(p => p.Position.Distance(leaderParty.Position))
                    .FirstOrDefault();

                if (nearbyFriendlySiege != null)
                {
                    var siegeTarget = nearbyFriendlySiege.BesiegerCamp?.SiegeEvent?.BesiegedSettlement;
                    if (siegeTarget != null && CanSafelyJoinSiege(siegeTarget, nearbyFriendlySiege, armyScore, warFaction))
                    {
                        var joinNav = GetNavTypeFor(leaderParty, siegeTarget, warFaction);
                        if (joinNav == MobileParty.NavigationType.Naval
                            && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;

                        OrderBesiege(leaderParty, siegeTarget, joinNav, true);
                        return;
                    }
                }

                if (_playerChosenSiegeTargets.Count > 0)
                {
                    // Player personally leading: never auto-issue siege orders over their head.
                    if (leaderParty == MobileParty.MainParty) return;

                    Settlement nextTarget = null;

                    while (_playerChosenSiegeTargets.Count > 0)
                    {
                        var candidate = _playerChosenSiegeTargets[0];

                        bool stillValidTarget = candidate != null &&
                            candidate.IsFortification &&
                            !candidate.IsHideout &&
                            candidate.MapFaction != null &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, candidate.MapFaction) &&
                            !candidate.IsUnderSiege;

                        if (stillValidTarget)
                        {
                            nextTarget = candidate;
                            break;
                        }


                        _playerChosenSiegeTargets.RemoveAt(0);
                    }

                    // ← THE FIX: only issue the order if we actually found one.
                    // A lone leader (army of 1) can't assault fortifications alone, so it
                    // skips this manual queue — but it must NOT return here, or the army
                    // would stand idle forever instead of fighting/supporting below.
                    if (nextTarget != null && !isSoloLeader)
                    {
                        if (SendViaPortIfSeaIsCloser(leaderParty, nextTarget, warFaction)) return;


                        var navType = GetNavTypeFor(leaderParty, nextTarget, warFaction);
                        if (navType == MobileParty.NavigationType.Naval
                            && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا

                        OrderBesiege(
                            leaderParty, nextTarget, GetNavTypeFor(leaderParty, nextTarget, warFaction), true);

                        return;
                    }
                    // else: queue empty (or solo leader) — fall through to section 4, don't return
                }


                // ── 4. BESIEGE NEAREST WEAK ENEMY SETTLEMENT ─────────────────────────────
                if (!isSoloLeader)
                {
                    Func<Settlement, bool> validSiegeTarget = s => s != null &&
                        s.IsFortification &&
                        s.IsHideout == false &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                        !s.IsUnderSiege &&
                        armyScore >= SettlementStrength(s) * Settings.SiegeStrengthRatio;

                    // Keep the previously chosen target while it stays valid. Re-picking the
                    // "best" fief every tick made the army flip-flop: validity changes day
                    // to day (garrison, militia, someone else starting a siege), so the army
                    // kept entering and leaving the same fief / turning back mid-route.
                    Settlement nearestEnemySettlement = _committedSiegeTarget != null && validSiegeTarget(_committedSiegeTarget)
                        ? _committedSiegeTarget
                        : allSettlements.Where(validSiegeTarget)
                            .OrderByDescending(s => GetSettlementValueScore(s, leaderParty, warFaction))
                            .FirstOrDefault();

                    if (nearestEnemySettlement != null)
                    {
                        _committedSiegeTarget = nearestEnemySettlement;

                        // Target-aware navigation (same as the manual-target path): decide
                        // naval vs land from the TARGET, not from whether we are at sea —
                        // ordering a land path toward a fief across water made the army
                        // wander along the coast and turn back to town.
                        var navType = GetNavTypeFor(leaderParty, nearestEnemySettlement, warFaction);
                        if (navType == MobileParty.NavigationType.Naval
                            && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;
                        OrderBesiege(leaderParty, nearestEnemySettlement, navType, true);
                        return;
                    }
                    _committedSiegeTarget = null;
                }

                // ── 4.4 ضعيف جداً للحصار → راحة وعلاج، أو تفكيك لو الراحة ما نفعت ──
                if (Settings.AutoRestEnabled &&   // when rest is disabled the army keeps moving instead
                    !isSoloLeader && _playerChosenSiegeTargets.Count == 0 &&
                    CanDisbandForWeakness() &&
                    IsTooWeakToBesiege(warFaction, armyScore))
                {
                    if (CampaignTime.Now.ToHours - _lastRestEndHours < RestCooldownHours)
                    {
                        ShowModMessage(new TextObject("{=CLANARMY_MSG_WEAK_AFTER_REST}The army is too weak to besiege again after resting — disbanding."));
                        DissolveArmy();
                        return;
                    }
                    if (BeginRest(leaderParty, warFaction)) return;
                }

                // ── 4.5 ATTACK NEARBY ENEMY ARMY IF WE'RE AT LEAST 2X STRONGER ────────────
                var nearbyEnemyArmy = allParties
                    .Where(p => p != null &&
                        p.IsActive &&
                        p.Army != null &&
                        p.Army.LeaderParty == p &&
                        p.IsLordParty == true &&
                        p.IsCaravan == false &&
                        p.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                        p.MapEvent == null &&
                        p.Position.Distance(leaderParty.Position) < 60f)
                    .OrderBy(p => p.Position.Distance(leaderParty.Position))
                    .FirstOrDefault(p => armyScore >= ArmyStrength(p.Army) * 2.0f);

                if (nearbyEnemyArmy != null)
                {
                    if (GetNavType(leaderParty) == MobileParty.NavigationType.Naval
    && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                    OrderEngage(
                        leaderParty,
                        nearbyEnemyArmy,
                        GetNavType(leaderParty),
                        true);
                    return;
                }


                // ── 6. SUPPORT A FRIENDLY BESIEGING ARMY (fallback) ──────────────────────
                var kingdom = playerClan.Kingdom;
                var friendlyBesiegingArmy = kingdom == null ? null : kingdom.Armies
                    .Where(a => a != null &&
                        a != _clanArmy &&
                        a.LeaderParty != null &&
                        a.LeaderParty.IsActive &&
                        a.LeaderParty.BesiegerCamp != null &&
                        a.LeaderParty.BesiegerCamp.SiegeEvent != null &&
                        a.LeaderParty.BesiegerCamp.SiegeEvent.BesiegedSettlement != null &&
                        IsFriendlyBesieger(a.LeaderParty, warFaction))
                    .OrderBy(a => a.LeaderParty.Position.DistanceSquared(leaderParty.Position))
                    .FirstOrDefault();

                if (friendlyBesiegingArmy != null)
                {
                    var siegeTarget = friendlyBesiegingArmy.LeaderParty.BesiegerCamp.SiegeEvent.BesiegedSettlement;
                    var supportNav = GetNavTypeFor(leaderParty, siegeTarget, warFaction);
                    if (supportNav == MobileParty.NavigationType.Naval
                        && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;
                    OrderBesiege(leaderParty, siegeTarget, supportNav, true);
                    return;
                }



                // ── 2. JOIN A NEARBY ARMY FIELD BATTLE ───────────────────────────────────
                var nearbyArmyBattle = _cachedOwnParties
                    .Where(p => p != null &&
                        p.IsActive &&
                        p.IsLordParty &&
                        p.IsBandit == false &&
                        p.MapFaction == warFaction &&
                        p != leaderParty &&
                        p.MapEvent != null &&
                        p.MapEvent.IsFieldBattle &&
                        p.MapEvent.InvolvedParties.Any(ep =>
                            ep != null &&
                            ep.MobileParty != null &&
                            ep.MobileParty.Army != null &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, ep.MobileParty.MapFaction)) &&
                        p.Position.Distance(leaderParty.Position) < 60f)
                    .OrderBy(p => p.Position.Distance(leaderParty.Position))
                    .FirstOrDefault(p =>
                    {
                        var enemyArmy = p.MapEvent.InvolvedParties
                            .Where(ep => ep != null && ep.MobileParty != null && ep.MobileParty.Army != null &&
                                FactionManager.IsAtWarAgainstFaction(warFaction, ep.MobileParty.MapFaction)
                                )
                            .Select(ep => ep.MobileParty.Army)
                            .FirstOrDefault();

                        if (enemyArmy == null) return false;

                        float alliedCombinedScore = armyScore + ArmyStrength(p.Army);
                        float enemyScore = ArmyStrength(enemyArmy);

                        return alliedCombinedScore >= enemyScore * 2.0f;
                    });

                // ← ADDED: actually use the result
                if (nearbyArmyBattle != null && nearbyArmyBattle.MapEvent != null)
                {
                    var enemyArmy = nearbyArmyBattle.MapEvent.InvolvedParties
                        .Where(ep => ep != null && ep.MobileParty != null && ep.MobileParty.Army != null &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, ep.MobileParty.MapFaction))
                        .Select(ep => ep.MobileParty.Army)
                        .FirstOrDefault();

                    if (enemyArmy != null && enemyArmy.LeaderParty != null)
                    {
                        if (GetNavType(leaderParty) == MobileParty.NavigationType.Naval
                        && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                        OrderEngage(
                            leaderParty,
                            enemyArmy.LeaderParty,
                            GetNavType(leaderParty),
                            true);
                        return;
                    }
                }



                // ── 5. ENGAGE NEAREST ENEMY PARTY ────────────────────────────────────────
                var nearestEnemy = allParties
                    .Where(p => p != null &&
                        p.IsActive &&
                        p.MapFaction != null &&
                        p.IsBandit == false &&
                        !p.IsGarrison &&
                        !p.IsCaravan &&
                        !p.IsVillager &&
                        p.CurrentSettlement == null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                        p.MapEvent == null &&
                        !p.IsMainParty &&
                        p.Position.Distance(leaderParty.Position) < 60f &&
                        armyScore >= PartyStrength(p) * 2.0f)
                    .OrderBy(p => p.Position.Distance(leaderParty.Position))
                    .FirstOrDefault();

                if (nearestEnemy != null)
                {
                    if (GetNavType(leaderParty) == MobileParty.NavigationType.Naval
                    && !EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                    OrderEngage(
                        leaderParty, nearestEnemy, GetNavType(leaderParty), true);
                    return;
                }


                // ── 1. Look for a coastal enemy settlement we can hit from the water ──
                if (IsModuleEnabled("NavalDLC"))
                {
                    bool leaderCanSail = leaderParty.Ships != null && leaderParty.Ships.Count > 0;

                    EnsureNavalDeparture(leaderParty, warFaction);
                    if (!leaderCanSail && !leaderParty.IsCurrentlyAtSea)
                    {
                        // Still on land with no ships: let the port walk and ship grant run
                        EnsureAtPortBeforeSailing(leaderParty, warFaction);
                        return;
                    }
                    var coastalTarget = allSettlements
                        .Where(s => s != null &&
                            s.IsFortification &&
                            s.IsHideout == false &&
                            s.IsTown == true &&
                            s.HasPort &&
                            s.MapFaction != null &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                            !s.IsUnderSiege)
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();

                    if (coastalTarget != null)
                    {
                        bool strongEnough = armyScore >= SettlementStrength(coastalTarget) * Settings.SiegeStrengthRatio;

                        if (strongEnough)
                        {
                            if (SendViaPortIfSeaIsCloser(leaderParty, coastalTarget, warFaction)) return;
                            if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                            OrderBesiege(
                                leaderParty,
                                coastalTarget,
                                MobileParty.NavigationType.Naval,
                                true);
                            return;

                        }
                    }


                    // ── 2. HELP A FRIENDLY COASTAL SETTLEMENT UNDER SIEGE (naval relief) ──────────
                    var coastalFriendlyUnderSiege = _cachedOwnSettlements
                        .Where(s => s != null &&
                            s.IsFortification &&
                            s.IsHideout == false &&
                            s.IsTown == true &&
                            s.MapFaction == warFaction &&
                            s.IsUnderSiege &&
                            s.SiegeEvent != null &&
                            s.SiegeEvent.BesiegerCamp != null &&
                            s.Position.Distance(leaderParty.Position) < 65f &&
                            s.SiegeEvent.BesiegerCamp.LeaderParty != null &&
                            s.HasPort)
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();

                    if (coastalFriendlyUnderSiege != null)
                    {
                        var besiegerParty = coastalFriendlyUnderSiege.SiegeEvent?.BesiegerCamp?.LeaderParty;
                        if (besiegerParty != null && besiegerParty.IsActive)
                        {
                            float enemyScore = 0f;
                            if (besiegerParty.Army != null)
                                enemyScore = ArmyStrength(besiegerParty.Army);
                            else
                                enemyScore = PartyStrength(besiegerParty);

                            float ourScore = armyScore;

                            var nearbyFriendlyParties = _cachedOwnParties
                                .Where(p => p != null &&
                                    p.IsActive &&
                                    p.MapFaction == warFaction &&
                                    !p.IsMainParty &&
                                    p.Army == null &&
                                    !p.IsCaravan &&
                                    !p.IsVillager &&
                                    p != leaderParty &&
                                    p.MapEvent == null &&
                                    p.Position.Distance(coastalFriendlyUnderSiege.Position) < 60f)
                                .ToList();

                            foreach (var friendly in nearbyFriendlyParties)
                                ourScore += PartyStrength(friendly);

                            bool canWin = ourScore >= enemyScore * 2.0f;

                            if (canWin)
                            {
                                if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                                OrderEngage(
                                        leaderParty,
                                        besiegerParty,
                                        MobileParty.NavigationType.Naval,
                                        true);
                                return;
                            }
                        }
                    }

                    // ── 3. HELP A FRIENDLY COASTAL VILLAGE UNDER RAID (naval relief) ──────────────
                    var coastalFriendlyVillageRaided = _cachedOwnSettlements
                        .Where(s => s != null &&
                            s.IsVillage &&
                            s.MapFaction == warFaction &&
                            s.IsUnderRaid &&
                            s.Position.Distance(leaderParty.Position) < 60f &&
                            s.HasPort)
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();

                    if (coastalFriendlyVillageRaided != null)
                    {
                        var raiderParty = allParties
                            .FirstOrDefault(p => p != null &&
                                p.IsActive &&
                                p.MapFaction != null &&
                                p.IsLordParty == true &&   // village raiders are lord parties
                                FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                                p.TargetSettlement == coastalFriendlyVillageRaided);

                        if (raiderParty != null)
                        {
                            float enemyScore = PartyStrength(raiderParty);
                            float ourScore = armyScore;

                            bool canWin = ourScore >= enemyScore * 2.0f;

                            if (canWin)
                            {
                                if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                                OrderEngage(
                                    leaderParty,
                                    raiderParty,
                                    MobileParty.NavigationType.Naval,
                                    true);

                                return;
                            }
                        }
                    }

                    // ── 4. Too strong to take — raid a coastal village instead ──
                    var coastalVillage = allSettlements
                        .Where(s => s != null &&
                            s.IsVillage &&
                            s.MapFaction != null &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                            s.HasPort &&
                            s.Position.Distance(leaderParty.Position) < 60f)
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();

                    if (coastalVillage != null)
                    {
                        if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                        OrderRaid(
                                leaderParty,
                                coastalVillage,
                                MobileParty.NavigationType.Naval,
                                true,   // first bool (I believe isFromPort)
                                true);  // isTargetingPort
                        return;
                    }


                    // ── 5. ENGAGE NEAREST ENEMY PARTY ────────────────────────────────────────
                    var nearestEnemy1 = allParties
                        .Where(p => p != null &&
                            p.IsActive &&
                            p.MapFaction != null &&
                            p.IsBandit == false &&
                            IsPartyAtSea(p) &&
                            FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                            p.MapEvent == null &&
                            p.Position.Distance(leaderParty.Position) < 60f &&
                           !p.IsMainParty)
                        .OrderBy(p => p.Position.Distance(leaderParty.Position))
                        .FirstOrDefault();

                    if (nearestEnemy1 != null)
                    {
                        if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                        OrderEngage(
                            leaderParty,
                            nearestEnemy1,
                            MobileParty.NavigationType.Naval,
                            true);
                        return; // BUG FIX #2: was missing — fell through into section 6
                    }
                    // ── 3. JOIN A NEARBY FRIENDLY SIEGE ──────────────────────────────────────
                    var nearbyFriendlySiegesail = _cachedOwnParties
                        .Where(p => p != null &&
                            p.IsActive &&
                            p.Army != null &&
                            p.MapFaction == warFaction &&
                            p != leaderParty &&
                            p.Position.Distance(leaderParty.Position) < 65f
                            && p.BesiegerCamp != null &&
                            p.BesiegerCamp.SiegeEvent != null &&
                            p.BesiegerCamp.SiegeEvent.BesiegedSettlement != null &&
                            IsFriendlyBesieger(p, warFaction))
                        .OrderBy(p => p.Position.Distance(leaderParty.Position))
                        .FirstOrDefault();

                    if (nearbyFriendlySiegesail != null)
                    {
                        var siegeTarget = nearbyFriendlySiegesail.BesiegerCamp?.SiegeEvent?.BesiegedSettlement;
                        if (siegeTarget != null && CanSafelyJoinSiege(siegeTarget, nearbyFriendlySiegesail, armyScore, warFaction))
                        {
                            if (!EnsureAtPortBeforeSailing(leaderParty, warFaction)) return;   // ← هنا
                            OrderBesiege(
                                leaderParty,
                                siegeTarget,
                                MobileParty.NavigationType.Naval,
                                true);
                            return;
                        }
                    }
                    // ── 5. Nothing worth hitting from the sea — disembark properly first ──
                    var landingSpot = (allSettlements ?? Enumerable.Empty<Settlement>())
                        .Concat(naturalSettelments ?? Enumerable.Empty<Settlement>())
                        .Where(s => s != null &&
                                    (s.IsTown || s.IsVillage) &&
                                    s.MapFaction != null &&
                                    !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                                    s.HasPort)
                        .Distinct()
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();

                    if (landingSpot != null)
                    {

                        OrderVisit(
                            leaderParty,
                            landingSpot,
                            MobileParty.NavigationType.Naval,
                            false, false);
                    }

                }
                // ── LAST RESORT: nothing to fight, raid, or besiege — head toward the
                // ── 5.5 RAID NEAREST ENEMY VILLAGE (don't just wander when idle) ─────────
                var nearestEnemyVillage = allSettlements
                    .Where(s => s != null &&
                        s.IsVillage &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction) &&
                        s.Village != null &&
                        !s.IsUnderRaid &&
                        s.Position.Distance(leaderParty.Position) <= 60f)
                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                    .FirstOrDefault();

                // While at sea the naval block above already handled coastal raiding and
                // landing — issuing a naval OrderRaid here with the land parameters
                // (isFromPort=false, isTargetingPort=false) would be wrong.
                if (nearestEnemyVillage != null && !leaderParty.IsCurrentlyAtSea && IsPartyActionReady(leaderParty))
                {
                    OrderRaid(
                        leaderParty,
                        nearestEnemyVillage,
                        GetNavType(leaderParty),
                        false,  // isFromPort: the party is on land
                        false); // isTargetingPort: a village isn't a port
                    return;
                }


            }
            catch (Exception e)
            {
                ModLogger.LogError("PushArmyToAction", e);
            }
        }


        private readonly Dictionary<Army, float> _armyStrengthCache = new Dictionary<Army, float>();
        private readonly Dictionary<MobileParty, float> _partyStrengthCache = new Dictionary<MobileParty, float>();
        private readonly Dictionary<Settlement, float> _settlementStrengthCache = new Dictionary<Settlement, float>();

        private void ClearStrengthCache()
        {
            _armyStrengthCache.Clear();
            _partyStrengthCache.Clear();
            _settlementStrengthCache.Clear();
        }

        private float ArmyStrength(Army army)
        {
            if (army == null) return 0f;
            if (!_armyStrengthCache.TryGetValue(army, out float v))
            {
                v = GetArmyStrengthScore(army);
                _armyStrengthCache[army] = v;
            }
            return v;
        }

        private float PartyStrength(MobileParty party)
        {
            if (party == null) return 0f;
            if (!_partyStrengthCache.TryGetValue(party, out float v))
            {
                v = GetPartyStrengthScore(party);
                _partyStrengthCache[party] = v;
            }
            return v;
        }

        private float SettlementStrength(Settlement settlement)
        {
            if (settlement == null) return 0f;
            if (!_settlementStrengthCache.TryGetValue(settlement, out float v))
            {
                v = GetSettlementStrengthScore(settlement);
                _settlementStrengthCache[settlement] = v;
            }
            return v;
        }

        private bool IsPartyAtSea(MobileParty party)
        {
            if (party == null) return false;
            return party.IsCurrentlyAtSea;
        }
        private bool _firstArmyFormed = false; // ← NEW: true only after an army has actually been created this war

        private bool IsFriendlyBesieger(MobileParty besiegerLeaderParty, IFaction warFaction)
        {
            try
            {
                if (besiegerLeaderParty == null || warFaction == null) return false;
                var besiegerFaction = besiegerLeaderParty.MapFaction;
                if (besiegerFaction == null) return false;

                if (FactionManager.IsAtWarAgainstFaction(warFaction, besiegerFaction)) return false;

                if (besiegerFaction == warFaction) return true;

                var besiegerClan = besiegerLeaderParty.LeaderHero?.Clan;
                if (besiegerClan != null && Clan.PlayerClan != null)
                {
                    int relation = besiegerClan.GetRelationWithClan(Clan.PlayerClan);
                    // Relations run -100..100 in game — the old >= 200 could never pass.
                    if (relation >= 20) return true;
                }

                return false;
            }
            catch (Exception e)
            {
                ModLogger.LogError("isfriendlybesieger", e);
                return false;
            }
        }
        // Garrison + militia + walls. Counting only the garrison made every
        // SiegeStrengthRatio check measure against an artificially weak defender
        // (militia fight alongside the garrison during a siege).
        private float GetSettlementStrengthScore(Settlement settlement)
        {
            if (settlement == null) return 0f;

            float score = GetRosterStrength(settlement.Town?.GarrisonParty?.MemberRoster);

            // Militia are low-tier troops, but they do take part in the defense —
            // count each one like a weight-1 garrison troop.
            score += settlement.Militia;

            // Walls (level 1–3) are real defensive strength the old baseline ignored.
            if (settlement.Town != null)
                score += settlement.Town.GetWallLevel() * 100f;

            return score;
        }
        private CampaignTime _nextThreatCheck = CampaignTime.Zero;

        private bool ShouldRunThreatCheck()
        {
            if (CampaignTime.Now < _nextThreatCheck) return false;
            _nextThreatCheck = CampaignTime.Now + CampaignTime.Hours(1f);
            return true;
        }
        private float GetArmyStrengthScore(Army army)
        {
            if (army == null) return 0f;
            float score = 0f;
            foreach (var party in army.Parties)
            {
                score += GetPartyStrengthScore(party);
            }
            return score;
        }



        internal void TryDeployArmy()
        {
            try
            {
                if (!Settings.AutoFormArmies) return;   // master switch: auto army formation disabled in mod settings
                if (_armyDeployed) return;
                if (!IsPlayerReady()) return;
                if (_dissolveCooldownDays > 0) return;
                if (_createArmyRetryCooldownDays > 0) return; // ← NEW: don't re-ask/re-attempt while on cooldown
                var playerClan = Clan.PlayerClan;
                var kingdom = playerClan.Kingdom;
                if (kingdom == null) return;
                if (playerClan.IsUnderMercenaryService) return;

                bool atWar = Kingdom.All.Any(k =>
                    k != kingdom && FactionManager.IsAtWarAgainstFaction(kingdom, k));
                if (!atWar) return;
                if (!HasEnemySettlements(kingdom)) return;

                CreateClanArmy(kingdom, Clan.PlayerClan);

                // ← بس سيت true إذا الآرمي اتشكلت فعلاً
                if (_clanArmy != null && _clanArmy.LeaderParty != null && _clanArmy.LeaderParty.IsActive)
                {
                    _armyDeployed = true;
                    // The dissolve cooldown is gated on this flag — if it never becomes
                    // true the cooldown stays 0 and a disbanded army re-forms next day.
                    _firstArmyFormed = true;
                }
            }
            catch (Exception e)
            {
                ModLogger.LogError("trydeployarmy", e);  // ← NEW

            }
        }


        [SaveableField(1)]
        private MobileParty _clanArmyLeaderPartyRef = null;
        private float GetDistanceToNearestEnemySettlement(MobileParty leaderParty, IFaction warFaction)
        {
            try
            {
                var nearestEnemy = Settlement.All
                    .Where(s => s != null &&
                        s.IsFortification &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction))
                    .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                    .FirstOrDefault();

                if (nearestEnemy == null) return 0f; // no enemy settlements at all — don't treat as "far"
                return nearestEnemy.Position.Distance(leaderParty.Position);
            }
            catch { return 0f; }
        }

        // Checks if the leader's current position is safe enough to form an army
        // out in the open — no strong nearby enemy party or army that could crush
        // them mid-formation.
        private bool IsPositionSafeForArmyFormation(MobileParty leaderParty, IFaction warFaction)
        {
            try
            {
                if (leaderParty == null) return false;

                const float dangerRadius = 6f;

                var nearbyEnemy = MobileParty.All
                    .Where(p => p != null &&
                        p.IsActive &&
                        p.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(warFaction, p.MapFaction) &&
                        p.MapEvent == null &&
                        p.Position.Distance(leaderParty.Position) < dangerRadius)
                    .ToList();

                if (nearbyEnemy.Count == 0) return true;

                float nearbyEnemyStrength = nearbyEnemy.Sum(p => (float)p.MemberRoster.TotalManCount);
                float ourStrength = leaderParty.MemberRoster.TotalManCount;

                // Only unsafe if the nearby enemy presence meaningfully outnumbers us.
                return nearbyEnemyStrength < ourStrength * 1.5f;
            }
            catch
            {
                return false; // if we can't verify safety, err cautious
            }
        }

        // AllowPartiesInFriendlySettlements is now a mod setting (Army Behavior group).

        private List<MobileParty> GetAvailableClanParties(Kingdom kingdom, MobileParty leaderParty, Clan playerClan)
        {
            if (kingdom == null || leaderParty == null)
                return new List<MobileParty>();

            return MobileParty.All
                .Where(p => p != null
                    && p.IsActive
                    && p.IsLordParty
                    && p.LeaderHero != null
                    && p.LeaderHero.IsAlive
                    && !p.LeaderHero.IsPrisoner
                    && p.LeaderHero.Clan != null
                    && p.LeaderHero.Clan.Kingdom == kingdom
                    && p.LeaderHero != Hero.MainHero
                    // Exclude the ruler's own clan — unless it IS the player's clan,
                    // otherwise AllowOwnClanPartiesToJoin never applies to a ruler
                    // player and a single-clan kingdom can never form an army at all.
                    && (p.LeaderHero.Clan != kingdom.RulingClan || p.LeaderHero.Clan == playerClan)
                    && !p.IsMainParty
                    && p.MemberRoster.TotalManCount >= Settings.MinPartySizeToJoin
                    && p.Army == null
                    && p.MapEvent == null
                    && p.SiegeEvent == null
                    && (p.CurrentSettlement == null ||
                        (Settings.AllowPartiesInFriendlySettlements
                            && !p.CurrentSettlement.IsUnderSiege
                            && p.CurrentSettlement.MapFaction != null
                            && !FactionManager.IsAtWarAgainstFaction(kingdom, p.CurrentSettlement.MapFaction)))
                    && p != leaderParty
                    && (Settings.AllowOwnClanPartiesToJoin || p.LeaderHero.Clan != playerClan)
                    && !kingdom.Armies.Any(a => a != null && a.Parties.Contains(p)))
                .OrderBy(p => p.Position.Distance(leaderParty.Position))
                .ToList();
        }
        private void CreateClanArmy(Kingdom kingdom, Clan playerClan)
        {
            if (!HasEnemySettlements(kingdom))
            {
                return;
            }
            RefreshEnemyCache(kingdom);
            try
            {

                if (_clanArmy != null && _clanArmy.LeaderParty != null && _clanArmy.LeaderParty.IsActive)
                    return;



                var eligibleLeaders = playerClan.Heroes
                    .Where(h => h != Hero.MainHero && h.IsAlive && h.PartyBelongedTo != null
                        && h.PartyBelongedTo.IsActive && !h.PartyBelongedTo.IsMainParty
                        && h.PartyBelongedTo.IsLordParty
                        && h.PartyBelongedTo.Army == null
                        && h.PartyBelongedTo.MemberRoster.TotalManCount >= Settings.MinLeaderPartySize
                        && h.PartyBelongedTo.MapFaction == kingdom
                        && !kingdom.Armies.Any(a => a != null && a.LeaderParty != null && a.Parties.Contains(h.PartyBelongedTo))
                        && IsPartyFromPlayerClan(h.PartyBelongedTo))
                    .ToList();

                // Marshal system: the player-appointed companion leads the army when he
                // is eligible; otherwise the strongest clan party leads (auto mode).
                var leaderHero = Settings.MarshalSystemEnabled && _marshalHero != null
                    && eligibleLeaders.Contains(_marshalHero)
                    ? _marshalHero
                    : eligibleLeaders
                        .OrderByDescending(h => h.PartyBelongedTo.MemberRoster.TotalManCount)
                        .FirstOrDefault();

                if (leaderHero == null)
                {
                    return;
                }


                var leaderParty = leaderHero.PartyBelongedTo;
                if (Clan.PlayerClan.Influence < Settings.InfluenceRequiredToForm) return;
                var clanParties = GetAvailableClanParties(kingdom, leaderParty, Clan.PlayerClan);
                if (clanParties.Count == 0)
                    return;
                if (leaderParty == null || !leaderParty.IsActive) return;

                IFaction warFactionForSafety = kingdom;

                if (!IsPositionSafeForArmyFormation(leaderParty, warFactionForSafety))
                {
                    var currentSettlement = leaderParty.CurrentSettlement;

                    // Trapped inside a besieged settlement: no order can be issued from
                    // in there — wait for the siege to resolve instead of looping daily.
                    if (currentSettlement != null && currentSettlement.IsUnderSiege)
                        return;

                    // Already inside a safe settlement: that IS a staging point. OrderVisit
                    // can never be issued from within a settlement (IsPartyActionReady is
                    // always false there), so trying to "walk to staging" would freeze army
                    // formation forever — fall through and form right here instead.
                    if (currentSettlement == null)
                    {
                        // Current position is dangerous — head to the nearest safe forward
                        // staging point instead of forming the army out in the open here.
                        var stagingSettlement = GetForwardStagingSettlement(kingdom, leaderParty);
                        if (stagingSettlement != null && IsPartyActionReady(leaderParty))
                        {
                            OrderVisit(
                                leaderParty, stagingSettlement,
                                MobileParty.NavigationType.Default, false, false);
                        }
                        return;
                    }
                }

                // Position is safe (or the leader is already inside a settlement) — proceed
                // to form the army; no need to physically enter a settlement first.


                int availableParties = CountAvailableKingdomParties(kingdom, playerClan, leaderParty);
                if (availableParties <= 0)
                {
                    return;
                }

                int armyCap = RollArmyCap();


                var candidateParties = GetAvailableClanParties(kingdom, leaderParty, playerClan)
                    .Take(armyCap)
                    .ToList();

                // ── Roll each party's actual invite cost NOW, so the check and the real invite match exactly ──
                var inviteCosts = new Dictionary<MobileParty, float>();
                foreach (var p in candidateParties)
                {
                    // Own-clan invites are free — summoning your own clan's parties
                    // never spends influence.
                    inviteCosts[p] = p.LeaderHero?.Clan == Clan.PlayerClan
                        ? 0f
                        : MBRandom.RandomInt(8, 20) * Settings.InfluenceCostMultiplier;
                }
                float totalInviteCost = inviteCosts.Values.Sum();

                // ── If we can't afford everyone, drop the most expensive invites first
                // until the remaining group fits the player's current influence. ──────────
                if (playerClan.Influence < totalInviteCost)
                {


                    var sortedByCostDesc = candidateParties
                        .OrderByDescending(p => inviteCosts[p])
                        .ToList();

                    while (sortedByCostDesc.Count > 0 && totalInviteCost > playerClan.Influence)
                    {
                        var mostExpensive = sortedByCostDesc[0];
                        totalInviteCost -= inviteCosts[mostExpensive];
                        inviteCosts.Remove(mostExpensive);
                        sortedByCostDesc.RemoveAt(0);
                    }

                    candidateParties = sortedByCostDesc;

                    if (candidateParties.Count == 0)
                    {
                        _shouldRetryArmy = true;
                        _retryDayCounter = 0;
                        return;
                    }


                }



                try
                {
                    if (Settings.ConfirmArmyCreation)
                    {
                        if (_confirmationPending)
                        {
                            // Safety: if the inquiry was replaced by another popup
                            // without invoking our callbacks, unblock after 6 game-hours
                            // — otherwise _confirmationPending stays true forever and no
                            // army prompt can ever show again. Time is paused while the
                            // prompt is open, so this only advances once time flows.
                            if (CampaignTime.Now.ToHours - _pendingPromptStartHours <= 6.0) return;
                            _confirmationPending = false;
                            ResumeTimeAfterArmyPrompt();
                        }

                        _confirmationPending = true;
                        _pendingPromptStartHours = CampaignTime.Now.ToHours;
                        _shouldRetryArmy = false;

                        // ← Flavor messages only (button labels are now fixed —
                        // see the 3-option picker below — so "yes"/"no" strings
                        // from each tuple are no longer used, kept only as the
                        // message pool).
                        // عدد الرسائل في ملف اللغة (يجب أن يطابق عدد المفاتيح CLANARMY_MSG_01..23)
                        const int ArmyMessageCount = 23;

                        int msgIndex = MBRandom.RandomInt(1, ArmyMessageCount + 1);
                        string chosenMessage = new TextObject("{=CLANARMY_MSG_" + msgIndex.ToString("00") + "}"
                                + "{LEADER} is ready to lead an army of {COUNT} parties.")
                            .SetTextVariable("LEADER", leaderHero.Name)
                            .SetTextVariable("COUNT", candidateParties.Count)
                            .ToString();


                        // ← MERGED: one window, three outcomes — auto targeting, manual
                        // priority targeting, or decline for now. Replaces the old
                        // two-step flow (confirm → separate "choose target or auto?" popup)
                        // so the decision is made once, up front, before the army even exists.
                        var options = new List<InquiryElement>
                        {
                        new InquiryElement("auto", new TextObject("{=CLANARMY_OPT_AUTO}Let the army choose its own targets").ToString(), null),
                        new InquiryElement("manual", new TextObject("{=CLANARMY_OPT_MANUAL}I will choose priority targets myself").ToString(), null),
                        new InquiryElement("decline", new TextObject("{=CLANARMY_OPT_DECLINE}Not yet — wait").ToString(), null),
                        };
                        PauseForArmyPrompt();
                        MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                            new TextObject("{=CLANARMY_POPUP_TITLE}Our Marshal Asks To Deploy An Army").ToString(),
                            chosenMessage,
                            options,
                            true,
                            1, 1,
                            new TextObject("{=CLANARMY_BTN_CONFIRM}Confirm").ToString(), "",
                            selected =>
                            {
                                try
                                {
                                    _confirmationPending = false;
                                    ResumeTimeAfterArmyPrompt();

                                    string choice = selected?.FirstOrDefault()?.Identifier as string;
                                    if (choice == null || choice == "decline")
                                    {
                                        _createArmyRetryCooldownDays = MBRandom.RandomInt(2, 4);
                                        _shouldRetryArmy = true;
                                        _retryDayCounter = 0;
                                        return;
                                    }

                                    var targetSettlement = leaderParty.CurrentSettlement
                                        ?? leaderParty.TargetSettlement
                                        ?? GetForwardStagingSettlement(kingdom, leaderParty);

                                    if (targetSettlement == null)
                                    {
                                        _shouldRetryArmy = true;
                                        _retryDayCounter = 0;
                                        return;
                                    }

                                    kingdom.CreateArmy(leaderHero, targetSettlement, Army.ArmyTypes.Besieger);
                                    Army newArmy = leaderParty.Army;

                                    if (newArmy == null)
                                    {
                                        _shouldRetryArmy = true;
                                        _retryDayCounter = 0;
                                        return;
                                    }

                                    newArmy.ArmyOwner = leaderHero;
                                    newArmy.Cohesion = 100f;

                                    _clanArmy = newArmy;
                                    _armyWaitDays = 0;
                                    _clanArmyLeaderPartyRef = newArmy.LeaderParty ?? leaderParty;


                                    ShowModMessage(new TextObject("{=CLANARMY_MSG_FORMED}{LEADER}'s army has been formed and is ready for war!").SetTextVariable("LEADER", leaderHero.Name.ToString()));

                                    InviteClansIndependent(newArmy, kingdom, playerClan, inviteCosts);

                                    // ← No second popup anymore. If the player asked for
                                    // manual targeting, open the picker directly — same
                                    // window's decision carries straight through.
                                    if (choice == "manual")
                                    {
                                        _awaitingManualTargets = true;
                                        _manualTargetingStartHours = CampaignTime.Now.ToHours;
                                        _noDisbandUntilHours = CampaignTime.Now.ToHours + 96.0;   // حماية من التفكيك أثناء الاختيار وبعده
                                        PauseForArmyPrompt();
                                        ShowSiegeTargetSelection(kingdom, leaderParty, null, OnManualTargetingFinished);
                                    }
                                    // choice == "auto" → do nothing further, existing AI
                                    // logic in PushArmyToAction decides targets as normal.
                                }
                                catch (Exception e)
                                {
                                    // The manual-picking branch pauses time before opening
                                    // the picker — resume it here or the game stays frozen.
                                    _confirmationPending = false;
                                    ResumeTimeAfterArmyPrompt();
                                    ModLogger.LogError("ConfirmArmyCreation_Callback", e);
                                }
                            },
                            cancelled =>
                            {
                                try
                                {
                                    _confirmationPending = false;
                                    ResumeTimeAfterArmyPrompt();
                                    _createArmyRetryCooldownDays = MBRandom.RandomInt(2, 4);
                                    _shouldRetryArmy = true;
                                    _retryDayCounter = 0;
                                }
                                catch (Exception e)
                                {
                                    _confirmationPending = false;
                                    ModLogger.LogError("ConfirmArmyCreation_CancelCallback", e);
                                }
                            }
                        ));

                    }
                    else
                    {
                        var targetSettlement = leaderParty.CurrentSettlement
                            ?? leaderParty.TargetSettlement
                            ?? GetForwardStagingSettlement(kingdom, leaderParty);

                        // Same guard as the popup path: if every settlement is unavailable
                        // (all besieged / out of reach), never call CreateArmy with null.
                        if (targetSettlement == null)
                        {
                            _shouldRetryArmy = true;
                            _retryDayCounter = 0;
                            return;
                        }

                        kingdom.CreateArmy(leaderHero, targetSettlement, Army.ArmyTypes.Besieger);
                        Army newArmy = leaderParty.Army;

                        if (newArmy == null)
                        {
                            return;
                        }

                        newArmy.ArmyOwner = leaderHero;
                        newArmy.Cohesion = 100f;



                        _clanArmy = newArmy;
                        _armyWaitDays = 0;
                        _clanArmyLeaderPartyRef = newArmy.LeaderParty ?? leaderParty;



                        InviteClansIndependent(newArmy, kingdom, playerClan, inviteCosts);
                    }
                }
                catch (Exception e)
                {
                    // Reset the prompt flags too: a throw between PauseForArmyPrompt() and
                    // the inquiry callbacks would otherwise leave the game paused AND
                    // _confirmationPending stuck true (no army prompt would ever show again).
                    _confirmationPending = false;
                    ResumeTimeAfterArmyPrompt();
                    ModLogger.LogError("CreateClanArmy crush", e);
                }
            }
            catch (Exception e)
            {
                _confirmationPending = false;
                ResumeTimeAfterArmyPrompt();
                ModLogger.LogError("CreateClanArmy crush", e);
            }
        }
        private bool _armyPromptPausedGame = false;
        private CampaignTimeControlMode _timeModeBeforeArmyPrompt = CampaignTimeControlMode.Stop;

        // Pauses the campaign while the army popup is open. Safe to call twice.
        private void PauseForArmyPrompt()
        {
            try
            {
                var campaign = Campaign.Current;
                if (campaign == null) return;
                if (!_armyPromptPausedGame)
                {
                    _timeModeBeforeArmyPrompt = campaign.TimeControlMode;
                    _armyPromptPausedGame = true;
                }
                campaign.TimeControlMode = CampaignTimeControlMode.Stop;
            }
            catch (Exception e)
            {
                ModLogger.LogError("PauseForArmyPrompt", e);
            }
        }

        // Restores the time mode saved by PauseForArmyPrompt. Every popup/picker
        // callback (and the safety timeout) calls this so the game never stays
        // stuck on Stop after a prompt closes.
        private void ResumeTimeAfterArmyPrompt()
        {
            try
            {
                if (!_armyPromptPausedGame) return;
                _armyPromptPausedGame = false;
                var campaign = Campaign.Current;
                if (campaign == null) return;
                // Only restore if the player has not changed the mode themselves meanwhile.
                if (campaign.TimeControlMode == CampaignTimeControlMode.Stop)
                    campaign.TimeControlMode = _timeModeBeforeArmyPrompt;
            }
            catch (Exception e)
            {
                ModLogger.LogError("ResumeTimeAfterArmyPrompt", e);
            }
        }
        // True if at least one settlement belonging to a faction we're at war with exists.
        // Uses the same enemy criteria as GetForwardStagingSettlement / PushArmyToAction.
        private bool HasEnemySettlements(Kingdom kingdom)
        {
            try
            {
                if (kingdom == null) return false;

                return Settlement.All.Any(s => s != null &&
                    s.IsFortification &&
                    !s.IsHideout &&
                    s.MapFaction != null &&
                    FactionManager.IsAtWarAgainstFaction(kingdom, s.MapFaction));
            }
            catch (Exception e)
            {
                ModLogger.LogError("HasEnemySettlements", e);
                return false;
            }
        }
        private static readonly (float weight, int min, int max)[] ArmyCapTiers = new (float, int, int)[]
        {
            (0.50f, 7, 11),    // 50% — small army
            (0.35f, 12, 17),   // 35% — medium army
            (0.10f, 18, 24),   // 10% — large army
            (0.05f, 25, 35),   // 5%  — massive army
        };                     // sums to exactly 1.00


        private int RollArmyCap()
        {
            float roll = MBRandom.RandomFloat;
            float cumulative = 0f;

            foreach (var tier in ArmyCapTiers)
            {
                cumulative += tier.weight;
                if (roll < cumulative)
                    return Math.Min(Settings.MaxPartiesInArmy, MBRandom.RandomInt(tier.min, tier.max + 1)); // max is exclusive in RandomInt
            }

            var last = ArmyCapTiers[ArmyCapTiers.Length - 1];
            return Math.Min(Settings.MaxPartiesInArmy, MBRandom.RandomInt(last.min, last.max + 1));
        }
        private int _createArmyRetryCooldownDays = 0; // ← NEW: spaces out army-creation attempts by 2-3 days

        [NonSerialized]
        private bool _confirmationPending = false;
        [NonSerialized]
        private double _pendingPromptStartHours = 0;

        private int CountAvailableKingdomParties(Kingdom kingdom, Clan playerClan, MobileParty leaderParty)
        {
            try { return GetAvailableClanParties(kingdom, leaderParty, playerClan).Count; }
            catch { return 0; }
        }

        // ← RENAMED: Now makes parties INDEPENDENT instead of merged
        private void InviteClansIndependent(Army army, Kingdom kingdom, Clan playerClan, Dictionary<MobileParty, float> inviteCosts)
        {
            try
            {
                if (army == null || army.LeaderParty == null || !army.LeaderParty.IsActive) return;

                _invitedPartiesPending.Clear();

                var leaderParty = army.LeaderParty;
                int planned = inviteCosts != null ? inviteCosts.Count : 0;
                if (planned == 0) return;

                var available = GetAvailableClanParties(kingdom, leaderParty, playerClan);
                var availableSet = new HashSet<MobileParty>(available);
                // البارتيات المخطط لها تبقى مقبولة طالما ما زالت صالحة، دون إعادة فلاتر الحجم
                foreach (var p in inviteCosts.Keys)
                {
                    if (p != null && p.IsActive && p.Army == null && p.MapEvent == null && p.SiegeEvent == null
                        && p.LeaderHero != null && p.LeaderHero.IsAlive && !p.LeaderHero.IsPrisoner)
                        availableSet.Add(p);
                }
                // المخططون أولاً، ثم بدلاء بترتيب القرب
                var ordered = new List<MobileParty>(inviteCosts.Keys);
                foreach (var p in available)
                    if (!inviteCosts.ContainsKey(p)) ordered.Add(p);

                int joined = 0, failed = 0, skipped = 0;

                foreach (var party in ordered)
                {
                    if (joined >= planned) break;
                    if (party == null || !availableSet.Contains(party)) { skipped++; continue; }

                    float cost;
                    if (!inviteCosts.TryGetValue(party, out cost))
                        cost = MBRandom.RandomInt(8, 20) * Settings.InfluenceCostMultiplier;
                    if (party.LeaderHero?.Clan == Clan.PlayerClan) cost = 0f;   // own-clan invites are free

                    if (playerClan.Influence < cost) { skipped++; continue; }   // continue وليس break

                    try
                    {
                        float before = playerClan.Influence;
                        party.Army = army;

                        // تأكد أن الانضمام تم فعلاً قبل أي خصم
                        if (party.Army != army) { failed++; continue; }

                        joined++;
                        _invitedPartiesPending.Add(party);

                        float nativeCost = before - playerClan.Influence;
                        if (nativeCost > 0f)
                            ChangeClanInfluenceAction.Apply(playerClan, nativeCost);   // استرجاع خصم اللعبة

                        ChangeClanInfluenceAction.Apply(playerClan, -cost);

                        if (playerClan.Influence < 0f)
                            ChangeClanInfluenceAction.Apply(playerClan, -playerClan.Influence);
                    }
                    catch (Exception e)
                    {
                        failed++;
                        ModLogger.LogError("InviteClansIndependent_member", e);
                        try { if (party != null && party.Army == army) party.Army = null; } catch { }
                    }
                }

                ModLogger.Log("[Invite] planned=" + planned + " joined=" + joined
                    + " failed=" + failed + " skipped=" + skipped
                    + " influenceLeft=" + playerClan.Influence);
            }
            catch (Exception e)
            {
                ModLogger.LogError("InviteClansIndependent", e);
            }
        }
        [NonSerialized]
        private List<MobileParty> _invitedPartiesPending = new List<MobileParty>();

        private bool IsPartyFromPlayerClan(MobileParty party)
        {
            try
            {
                if (party == null || party.LeaderHero == null) return false;
                if (party.LeaderHero.Clan != Clan.PlayerClan) return false;
                return true;
            }
            catch { return false; }
        }

        private void MaintainArmyCohesion()
        {
            try
            {
                if (_clanArmy == null || _clanArmy.Kingdom == null) return;

                // Player opted out of automatic cohesion payments in the mod settings.
                if (!Settings.AutoMaintainCohesion) return;

                // Only spend influence to prop up cohesion once it's actually struggling.
                if (_clanArmy.Cohesion >= 50f) return;

                var playerClan = Clan.PlayerClan;
                if (playerClan == null) return;

                // Clan-only army (every party belongs to the player's own clan):
                // restoring cohesion costs no influence at all.
                bool clanOnlyArmy = true;
                foreach (var member in _clanArmy.Parties)
                {
                    if (member == null || member.LeaderHero?.Clan != Clan.PlayerClan) { clanOnlyArmy = false; break; }
                }
                if (clanOnlyArmy)
                {
                    _clanArmy.Cohesion = 100f;
                    ShowModMessage(new TextObject("{=CLANARMY_MSG_UPKEEP_FREE}Army cohesion upkeep: free — the army is made only of your own clan's parties (cohesion restored to 100)."));
                    return;
                }

                int fullCost = Math.Max(1, (int)Math.Round(MBRandom.RandomInt(15, 50) * Settings.InfluenceCostMultiplier));     // 15–49 inclusive — full restore to 100
                int partialCost = Math.Max(1, (int)Math.Round(MBRandom.RandomInt(10, 20) * Settings.InfluenceCostMultiplier));   // 10–19 inclusive — partial restore to 75

                if (playerClan.Influence >= fullCost)
                {
                    ChangeClanInfluenceAction.Apply(playerClan, -fullCost);
                    _clanArmy.Cohesion = 100f;

                    ShowModMessage(new TextObject("{=CLANARMY_MSG_UPKEEP_FULL}Army cohesion upkeep: -{COST} Influence (cohesion restored to 100).").SetTextVariable("COST", fullCost));
                }
                else if (playerClan.Influence >= partialCost)
                {
                    ChangeClanInfluenceAction.Apply(playerClan, -partialCost);
                    _clanArmy.Cohesion = Math.Max(_clanArmy.Cohesion, 75f);

                    ShowModMessage(new TextObject("{=CLANARMY_MSG_UPKEEP_PARTIAL}Army cohesion upkeep: -{COST} Influence (partial, cohesion raised to 75). Not enough for full upkeep ({FULL}).").SetTextVariable("COST", partialCost).SetTextVariable("FULL", fullCost));
                }
                else
                {
                    // Can't afford even the partial price — do nothing, try again next day.
                    ShowModMessage(new TextObject("{=CLANARMY_MSG_UPKEEP_NONE}Army cohesion is low and you lack the Influence to restore it ({HAVE}/{NEED}).").SetTextVariable("HAVE", (int)playerClan.Influence).SetTextVariable("NEED", partialCost));
                }
            }
            catch (Exception e)
            {
                ModLogger.LogError("MaintainArmyCohesion", e);
            }
        }

        // Finds the friendly/safe settlement that is closest to enemy territory —
        // i.e. the best forward staging point to gather and deploy the army from,
        // rather than just whichever friendly settlement happens to be nearest
        // to the leader's current position.
        private Settlement GetForwardStagingSettlement(Kingdom kingdom, MobileParty leaderParty)
        {
            try
            {
                var enemySettlements = Settlement.All
                    .Where(s => s != null &&
                        s.IsFortification &&
                        s.IsHideout == false &&
                        s.MapFaction != null &&
                        FactionManager.IsAtWarAgainstFaction(kingdom, s.MapFaction))
                    .ToList();

                var friendlySettlements = Settlement.All
                    .Where(s => s != null &&
                        (s.IsTown || s.IsCastle) &&
                        s.IsHideout == false &&
                        s.MapFaction != null &&
                        !FactionManager.IsAtWarAgainstFaction(kingdom, s.MapFaction))
                    .ToList();

                if (friendlySettlements.Count == 0) return null;

                // No enemy settlements to measure against (e.g. war just started,
                // enemy has no fortifications left) — fall back to nearest friendly.
                if (enemySettlements.Count == 0)
                {
                    return friendlySettlements
                        .OrderBy(s => s.Position.DistanceSquared(leaderParty.Position))
                        .FirstOrDefault();
                }

                // For each friendly settlement, find its distance to the CLOSEST enemy
                // settlement — that's how "forward" it is. Lower = closer to the front.
                var best = friendlySettlements
                    .Select(s => new
                    {
                        Settlement = s,
                        DistanceToFront = enemySettlements.Min(e => s.Position.DistanceSquared(e.Position))
                    })
                    .OrderBy(x => x.DistanceToFront)
                    .FirstOrDefault();

                return best?.Settlement;
            }
            catch (Exception e)
            {
                ModLogger.LogError("GetForwardStagingSettlement", e);
                return null;
            }
        }
        // إذا كان الطريق البحري (إلى أقرب ميناء ثم إلى الهدف) أقصر من الطريق البري،
        // يرسل القائد إلى أقرب ميناء صديق أولاً. يرجع true إذا أرسله إلى الميناء (يجب التوقف)،
        // وfalse إذا يستطيع الذهاب للهدف مباشرة.
        private bool SendViaPortIfSeaIsCloser(MobileParty leader, Settlement target, IFaction warFaction)
        {
            if (!IsModuleEnabled("NavalDLC")) return false;
            if (leader == null || target == null) return false;

            // في البحر: يكمل مباشرة
            if (leader.IsCurrentlyAtSea) return false;

            // داخل ميناء (مدينة أو قرية): ينطلق من هنا، ولا يحتاج للذهاب لميناء آخر
            if (leader.CurrentSettlement != null && leader.CurrentSettlement.HasPort) return false;
            // Stick with the port already chosen for this trip while it stays valid —
            // recomputing the "best" mid-route made the army reverse toward another
            // port (sail out, suddenly turn back to a town).
            Settlement bestPort = null;
            float bestSeaDistance = float.MaxValue;

            if (_committedPort != null && _committedPort.HasPort
                && (_committedPort.IsTown || _committedPort.IsVillage)
                && _committedPort.MapFaction != null
                && !FactionManager.IsAtWarAgainstFaction(warFaction, _committedPort.MapFaction))
            {
                bestPort = _committedPort;
            }

            if (bestPort == null)
            {
                foreach (var s in Settlement.All)
                {
                    if (s == null || !s.HasPort) continue;
                    if (!(s.IsTown || s.IsVillage)) continue; // القلعة لا تُعتبر ميناءً
                    if (s.MapFaction == null || FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction)) continue;

                    float seaDistance = leader.Position.Distance(s.Position) + s.Position.Distance(target.Position);
                    if (seaDistance < bestSeaDistance)
                    {
                        bestSeaDistance = seaDistance;
                        bestPort = s;
                    }
                }
                _committedPort = bestPort;
            }

            if (bestPort == null) return false;

            float landDistance = leader.Position.Distance(target.Position);
            bool hasShips = leader.Ships != null && leader.Ships.Count > 0;

            // البر أقرب ويملك سفناً: لا داعي للميناء
            if (hasShips && bestSeaDistance >= landDistance) return false;

            // لو الجيش بلا سفن: يذهب للميناء دائماً
            // لو الجيش متجه للميناء أصلاً: لا تعيد الأمر
            if (leader.TargetSettlement == bestPort) return true;

            // Inside an inland settlement the visit order itself makes the leader ride
            // out (same as a siege order), so never swallow the tick here: returning
            // true without issuing any order used to delay manual siege targets.
            if (IsPartyActionReady(leader) || leader.CurrentSettlement != null)
            {
                OrderVisit(
                    leader, bestPort, MobileParty.NavigationType.Default, false, false);

            }
            return true;
        }
        // Sends a party into the port and returns true once it is inside
        private bool EnterPort(MobileParty party, Settlement port)
        {
            if (party == null || !party.IsActive) return false;
            if (party.CurrentSettlement == port) return true;

            if (IsPartyActionReady(party) && party.TargetSettlement != port)
            {
                OrderVisit(
                    party, port, MobileParty.NavigationType.Default, false, false);
            }
            return false;
        }
        private bool EnsureAtPortBeforeSailing(MobileParty leader, IFaction warFaction)
        {
            if (leader == null) return false;
            if (leader.IsCurrentlyAtSea) return true;

            var port = GetNearestFriendlyPort(warFaction, leader);
            if (port == null) return false;

            // Leader must be inside the port first
            if (!EnterPort(leader, port)) return false;

            // Give the leader ships while it is inside
            if (leader.Ships == null || leader.Ships.Count == 0)
                GrantStarterShipsIfNeeded(leader, _clanArmy.LeaderParty);

            // Members must also be inside the same port
            bool membersReady = true;
            foreach (var member in _clanArmy.Parties.ToList())
            {
                if (member == null || !member.IsActive || member == leader) continue;
                if (member.IsCurrentlyAtSea) continue;

                if (!EnterPort(member, port))
                {
                    membersReady = false;
                    continue;
                }

                if (member.Ships == null || member.Ships.Count == 0)
                    GrantStarterShipsIfNeeded(member, _clanArmy.LeaderParty);
                if (member.Ships == null || member.Ships.Count == 0)
                    membersReady = false;
            }

            return membersReady && leader.Ships != null && leader.Ships.Count > 0;
        }

        // ═════════════ MARSHAL SYSTEM (optional MCM mode) ═════════════
        // In "Marshal system" mode the player talks to the governor of his own
        // town and appoints one of his companions as marshal; the marshal's party
        // then leads the mod's army. In auto mode (default) this conversation never
        // appears.
        public static void AddMarshalDialogs(CampaignGameStarter starter)
        {
            // EXTRA option on the EXISTING hero/governor conversation node
            // (hero_main_options): the vanilla lines ("How are things...", "I must
            // leave now", the recall option...) stay untouched — this player line
            // simply appears alongside them whenever the condition passes.
            starter.AddPlayerLine("clanarmy_marshal_choose", "hero_main_options", "close_window",
                "{=CLANARMY_MARSHAL_OFFER}I wish to name one of my companions as my marshal.",
                () => CanOfferMarshalTalk(),
                () => Instance?.ShowMarshalPicker(), 100);
        }

        private static bool CanOfferMarshalTalk()
        {
            try
            {
                if (!ClanPartiesFormArmySettings.Instance.MarshalSystemEnabled) return false;
                if (Instance == null) return false;

                // The governor of the town you are standing in (your appointed governor).
                var governor = Hero.OneToOneConversationHero;
                if (governor == null) return false;

                var town = MobileParty.MainParty?.CurrentSettlement;
                if (town == null || !town.IsTown || town.OwnerClan != Clan.PlayerClan) return false;
                if (town.Town == null || town.Town.Governor != governor) return false;

                // At least one companion currently leads a party of the player's clan.
                return Instance.GetMarshalCandidates().Count > 0;
            }
            catch { return false; }
        }

        public List<Hero> GetMarshalCandidates()
        {
            var list = new List<Hero>();
            try
            {
                foreach (var h in Clan.PlayerClan.Heroes)
                {
                    if (h == null || !h.IsAlive || !h.IsPlayerCompanion) continue;
                    var party = h.PartyBelongedTo;
                    if (party == null || !party.IsActive || !party.IsLordParty) continue;
                    // Must LEAD his own party — a companion merely riding in the
                    // player's own party (or another lord's) cannot lead the army.
                    if (party.LeaderHero != h) continue;
                    if (party.LeaderHero?.Clan != Clan.PlayerClan) continue;
                    if (party.Army != null) continue;   // already serving in an army
                    list.Add(h);
                }
            }
            catch (Exception e) { ModLogger.LogError("GetMarshalCandidates", e); }
            return list;
        }

        private void ShowMarshalPicker()
        {
            try
            {
                var candidates = GetMarshalCandidates();
                if (candidates.Count == 0)
                {
                    ShowModMessage(new TextObject("{=CLANARMY_MSG_MARSHAL_NONE}No companion of yours currently leads a party, so no marshal can be appointed."));
                    return;
                }

                var elements = candidates.Select(h => new InquiryElement(
                    h,
                    h.Name.ToString() + "  —  " + (h.PartyBelongedTo?.MemberRoster.TotalManCount ?? 0) + " troops",
                    null)).ToList();

                MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                    new TextObject("{=CLANARMY_MARSHAL_TITLE}Choose Your Marshal").ToString(),
                    new TextObject("{=CLANARMY_MARSHAL_DESC}Select the companion who will lead the clan army.").ToString(),
                    elements,
                    true, 1, 1,
                    new TextObject("{=CLANARMY_BTN_CONFIRM}Confirm").ToString(),
                    new TextObject("{=CLANARMY_BTN_CANCEL}Cancel").ToString(),
                    selected =>
                    {
                        try
                        {
                            var hero = selected?.Select(e => e.Identifier as Hero).FirstOrDefault(h => h != null);
                            if (hero == null) return;
                            _marshalHero = hero;
                            ShowModMessage(new TextObject("{=CLANARMY_MSG_MARSHAL_SET}{NAME} has been named your marshal — his party will lead the clan army.")
                                .SetTextVariable("NAME", hero.Name));
                        }
                        catch (Exception e) { ModLogger.LogError("ShowMarshalPicker_confirm", e); }
                    },
                    _ => { }));
            }
            catch (Exception e) { ModLogger.LogError("ShowMarshalPicker", e); }
        }

        // ══════════════ REST & RECOVER ══════════════
        private enum RestPhase { None, GoingToRest, Resting }
        private RestPhase _restPhase = RestPhase.None;
        private Settlement _restSettlement = null;
        private double _restStartHours = 0;
        private double _lastRestEndHours = -1000;

        // Siege strength ratio (was a 3.0 const) is now the "Strength ratio needed to besiege" mod setting.
        private const double RestMinHours = 24.0;   // أقل مدة راحة
        // Rest max duration (was a 96h const) is now the "Maximum rest duration (days)" mod setting.
        private const double RestTravelTimeoutHours = 72.0;   // لو ما وصل خلال 3 أيام نلغي
        private const double RestCooldownHours = 48.0;   // ضعف مرة ثانية قبلها = تفكيك
        private const float RestWoundedRatioDone = 0.05f;  // الجرحى <= 5% = انتهى العلاج

        private void ResetRestState()
        {
            _restPhase = RestPhase.None;
            _restSettlement = null;
            _restStartHours = 0;
            _lastRestEndHours = -1000;
        }

        private void EndRest()
        {
            _restPhase = RestPhase.None;
            _restSettlement = null;
            _lastRestEndHours = CampaignTime.Now.ToHours;
        }

        private void GetArmyTroopCounts(Army army, out int total, out int wounded)
        {
            total = 0; wounded = 0;
            if (army == null) return;
            foreach (var party in army.Parties)
            {
                if (party == null || !party.IsActive) continue;
                var roster = party.MemberRoster;
                for (int i = 0; i < roster.Count; i++)
                {
                    var e = roster.GetElementCopyAtIndex(i);
                    if (e.Character == null) continue;
                    total += e.Number;
                    wounded += e.WoundedNumber;
                }
            }
        }

        // true = في أهداف حصار عدو موجودة لكن ما فيها واحد نقدر عليه
        private bool IsTooWeakToBesiege(IFaction warFaction, float armyScore)
        {
            bool anyTarget = false;
            foreach (var s in Settlement.All)
            {
                if (s == null || s.IsHideout || !(s.IsTown || s.IsCastle)) continue;
                if (s.MapFaction == null || !FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction)) continue;
                if (s.IsUnderSiege) continue;
                anyTarget = true;
                if (armyScore >= GetSettlementStrengthScore(s) * Settings.SiegeStrengthRatio) return false;
            }
            return anyTarget;
        }

        // أقرب مدينة/قلعة ما أنا في حرب معها (المدن مفضلة لأن فيها مجندين أكثر)
        private Settlement FindRestSettlement(MobileParty leaderParty, IFaction warFaction)
        {
            Settlement best = null; float bestScore = float.MaxValue;
            foreach (var s in Settlement.All)
            {
                if (s == null || s.IsHideout || !(s.IsTown || s.IsCastle)) continue;
                if (s.MapFaction == null || FactionManager.IsAtWarAgainstFaction(warFaction, s.MapFaction)) continue;
                if (s.IsUnderSiege) continue;
                float score = s.Position.DistanceSquared(leaderParty.Position) * (s.IsTown ? 1f : 2f);
                if (score < bestScore) { bestScore = score; best = s; }
            }
            return best;
        }

        private bool BeginRest(MobileParty leaderParty, IFaction warFaction)
        {
            var cur = leaderParty.CurrentSettlement;
            bool alreadyInFriendly = cur != null && (cur.IsTown || cur.IsCastle) &&
                cur.MapFaction != null && !FactionManager.IsAtWarAgainstFaction(warFaction, cur.MapFaction);

            if (alreadyInFriendly)
            {
                _restSettlement = cur;
                _restPhase = RestPhase.Resting;
            }
            else
            {
                var target = FindRestSettlement(leaderParty, warFaction);
                if (target == null || !IsPartyActionReady(leaderParty)) return false;
                _restSettlement = target;
                _restPhase = RestPhase.GoingToRest;
                OrderVisit(leaderParty, target, GetNavType(leaderParty), false, false);
            }

            _restStartHours = CampaignTime.Now.ToHours;
            ShowModMessage(new TextObject("{=CLANARMY_MSG_RESTING}{LEADER}'s army is too weak to besiege — resting at {SETTLEMENT} to heal and recruit.").SetTextVariable("LEADER", leaderParty.LeaderHero?.Name.ToString() ?? "").SetTextVariable("SETTLEMENT", _restSettlement.Name.ToString()));
            return true;
        }

        // true = هذا التيك انصرف للراحة، لا تكمل PushArmyToAction
        private bool HandleRestPhase(MobileParty leaderParty, IFaction warFaction)
        {
            if (_restPhase == RestPhase.None) return false;
            if (!Settings.AutoRestEnabled) { ResetRestState(); return false; }   // rest disabled in mod settings
            double now = CampaignTime.Now.ToHours;

            // المستوطنة صارت غير صالحة (حرب/حصار)؟ نبدلها
            if (_restSettlement == null || _restSettlement.MapFaction == null ||
                FactionManager.IsAtWarAgainstFaction(warFaction, _restSettlement.MapFaction) ||
                _restSettlement.IsUnderSiege)
            {
                var alt = FindRestSettlement(leaderParty, warFaction);
                if (alt == null) { EndRest(); return false; }
                _restSettlement = alt;
                _restPhase = RestPhase.GoingToRest;
                _restStartHours = now;
            }

            // القائد طلع من المستوطنة أثناء الراحة (الـ AI) → نرجعه
            if (_restPhase == RestPhase.Resting && leaderParty.CurrentSettlement != _restSettlement)
            {
                _restPhase = RestPhase.GoingToRest;
                _restStartHours = now;
            }

            if (_restPhase == RestPhase.GoingToRest)
            {
                if (leaderParty.CurrentSettlement == _restSettlement)
                {
                    _restPhase = RestPhase.Resting;
                    _restStartHours = now;
                }
                else if (now - _restStartHours > RestTravelTimeoutHours)
                {
                    EndRest();
                    return false;
                }
                else
                {
                    if (IsPartyActionReady(leaderParty))
                        OrderVisit(leaderParty, _restSettlement, GetNavType(leaderParty), false, false);
                    return true;
                }
            }

            // ── Resting ──
            int total, wounded;
            GetArmyTroopCounts(_clanArmy, out total, out wounded);
            double elapsed = now - _restStartHours;
            bool healed = total > 0 && (float)wounded / total <= RestWoundedRatioDone;

            if (elapsed < RestMinHours || (!healed && elapsed < Settings.RestMaxDays * 24.0))
                return true;   // نكمل الانتظار

            // انتهت الراحة
            EndRest();
            if (!IsTooWeakToBesiege(warFaction, GetArmyStrengthScore(_clanArmy)))
            {
                ShowModMessage(new TextObject("{=CLANARMY_MSG_RECOVERED}The army has recovered and is ready to march."));
                return false;   // يرجع للمنطق العادي
            }

            ShowModMessage(new TextObject("{=CLANARMY_MSG_STILL_WEAK}The army is still too weak to take any fortress — disbanding."));

            if (!CanDisbandForWeakness()) return false;
            DissolveArmy();
            return true;
        }
        private void DissolveArmy()
        {
            try
            {
                ResetRestState();
                _committedSiegeTarget = null;
                _committedPort = null;
                var playerClan = Clan.PlayerClan;
                bool isAtWar = playerClan?.Kingdom != null &&
                    Kingdom.All.Any(k => k != playerClan.Kingdom && FactionManager.IsAtWarAgainstFaction(playerClan.Kingdom, k));

                if (IsPlayerInArmy())
                {

                    _clanArmy = null;
                    _clanArmyLeaderPartyRef = null;
                    _dissolveCooldownDays = (isAtWar && _firstArmyFormed) ? MBRandom.RandomInt(1, 3) : 0;
                    _armyDeployed = false;
                    _warJustDeclared = false;
                    _warDelayCounter = 0;
                    _playerChosenSiegeTargets.Clear();
                    _shouldRetryArmy = false;
                    _retryDayCounter = 0;
                    _armyWaitDays = 0;
                    return;
                }

                _shouldRetryArmy = false;

                if (_clanArmy != null)
                {
                    var disbandingArmy = _clanArmy;
                    foreach (var party in disbandingArmy.Parties.ToList())
                    {
                        try
                        {
                            if (party == null) continue;
                            if (party == disbandingArmy.LeaderParty) continue;
                            if (party.IsMainParty) continue;
                            if (party.Army != disbandingArmy) continue;
                            if (party.MapEvent != null) continue;
                            party.Army = null;
                        }
                        catch { }
                    }

                    // Also unbind the leader: leaving it attached keeps a one-party
                    // "orphan" army wandering until the engine disperses it on its own.
                    var orphanLeader = disbandingArmy.LeaderParty;
                    if (orphanLeader != null && orphanLeader.Army == disbandingArmy && !orphanLeader.IsMainParty)
                    {
                        try { orphanLeader.Army = null; } catch { }
                    }
                }

                _dissolveCooldownDays = (isAtWar && _firstArmyFormed) ? MBRandom.RandomInt(3, 6) : 0;
                _clanArmy = null;
                _armyDeployed = false;
                _warJustDeclared = false;
                _warDelayCounter = 0;
                _playerChosenSiegeTargets.Clear();
                _retryDayCounter = 0;
                _armyWaitDays = 0;
                _lastOrders.Clear();
            }
            catch (Exception e)
            {
                ModLogger.LogError("DissolveArmy crush", e);
            }
        }

    }
}