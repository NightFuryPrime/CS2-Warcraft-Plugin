using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using g3;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using WarcraftPlugin.Summons;
using static CounterStrikeSharp.API.Core.Listeners;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace WarcraftPlugin.Classes
{
    internal class Tinker : WarcraftClass
    {
        private readonly List<Drone> _drones = [];
#if WC_SMOKETEST
        internal Drone? FirstDroneForSmokeTest => _drones.Count == 0 ? null : _drones[0];
#endif
        private static readonly Vector _droneDefaultPosition = new(70, -70, 90);
        private static readonly int _droneUltimateAmount = 3;
        private Timer _ultimateEndTimer;
        private const int _ultimateTime = 20;
        private const float UltimateOrbitRadius = 80f;
        private const float UltimateOrbitSpeed = 2.25f;
        private bool _ultimateOrbitActive;
        private bool _isRegisteredWithDroneScheduler;
        private static readonly List<Tinker> DroneOwners = [];
        private static OnTick? _droneScheduler;

        public override string DisplayName => "Tinker";
        public override Color DefaultColor => Color.Teal;

        public override List<string> PreloadResources =>
        [
            "models/props/de_dust/hr_dust/dust_soccerball/dust_soccer_ball001.vmdl",
            "models/anubis/structures/pillar02_base01.vmdl"
        ];

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Attack Drone", "Deploy a drone that attacks nearby enemies. Damage and rocket chance scale with level."),
            new WarcraftAbility("Spare Parts", "4/8/12/16/20% chance to not lose ammo when firing."),
            new WarcraftAbility("Spring Trap", "Deploy a trap dealing 20 damage and launching enemies with 500/1000/1500/2000/2500 force."),
            new WarcraftCooldownAbility("Drone Swarm", "Summon a swarm of attack drones that damage all nearby enemies.", 50f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        internal static int ActiveDroneCount
        {
            get
            {
                var count = 0;
                foreach (var owner in DroneOwners)
                    count += owner._drones.Count;
                return count;
            }
        }

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventPlayerDeath>(PlayerDeath)
                .Hook<EventWeaponFire>(PlayerShoot)
                .Hook<EventDecoyStarted>(DecoyStart)
                .Hook<EventRoundEnd>(RoundEnd)
                .Hook<EventSpottedEnemy>(SpottedPlayer);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        private void SpottedPlayer(EventSpottedEnemy spotEvent)
        {
            if (_drones.Count != 0)
            {
                foreach (var drone in _drones)
                {
                    if (!drone.IsFireRateCooldown) drone.EnemySpotted(spotEvent.UserId);
                }
            }
        }

        private void PlayerShoot(EventWeaponFire fire)
        {
            if (fire.Userid?.Handle != Player?.Handle) return;

            if (Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(1), 20))
            {
                var pawn = Player.PlayerPawn?.Value;
                if (pawn == null) return;

                var activeWeapon = pawn.WeaponServices?.ActiveWeapon?.Value;
                if (activeWeapon != null && activeWeapon.IsValid)
                {
                    var maxClip = activeWeapon.As<CCSWeaponBase>()?.VData?.MaxClip1 ?? 0;
                    if (maxClip > 0 && activeWeapon.Clip1 >= 0 && activeWeapon.Clip1 < maxClip)
                    {
                        activeWeapon.Clip1++;
                        Warcraft.SafeSetStateChanged(activeWeapon, "CBasePlayerWeapon", "m_iClip1");
                    }
                }
            }
        }

        public override void OnPlayerSpawned()
        {
            if (Player == null || !Player.IsValid || !Player.IsAlive() || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                return;

            if (WarcraftPlayer.GetAbilityLevel(0) > 0)
            {
                ActivateDrones(1);
            }

            if (WarcraftPlayer.GetAbilityLevel(2) > 0)
            {
                Warcraft.NextFrameIfAlive(Player, (player, _) =>
                {
                    if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                        return;
                    if (player.GetWarcraftPlayer()?.GetClass() is not Tinker || player.GetWarcraftPlayer().GetAbilityLevel(2) <= 0)
                        return;

                    var decoy = player.GiveWeapon<CDecoyGrenade>("weapon_decoy");
                    if (decoy?.AttributeManager?.Item != null)
                    {
                        decoy.AttributeManager.Item.CustomName = Localizer["tinker.ability.2"];
                    }
                });
            }
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void ActivateDrones(int numberOfDrones)
        {
            DeactivateDrones();
            for (int i = 0; i < numberOfDrones; i++)
            {
                _drones.Add(new Drone(Player, _droneDefaultPosition.Clone()));
            }

            RegisterWithDroneScheduler();
        }

        private static void UpdateAllDrones()
        {
            using var measurement = WarcraftPlugin.Instance?.PerformanceDiagnostics?.Measure(PerformanceMetric.DroneTick) ?? default;
            for (var i = DroneOwners.Count - 1; i >= 0; i--)
                DroneOwners[i].UpdateDrones();
        }

        private void UpdateDrones()
        {
            if (!Player.IsAlive())
            {
                DeactivateDrones();
                return;
            }

            foreach (var drone in _drones)
            {
                if (_ultimateOrbitActive)
                {
                    drone.Position.X = UltimateOrbitRadius * (float)Math.Cos(drone.Angle);
                    drone.Position.Y = UltimateOrbitRadius * (float)Math.Sin(drone.Angle);
                    drone.Angle += UltimateOrbitSpeed * Server.TickInterval;
                    if (drone.Angle > 2 * Math.PI)
                    {
                        drone.Angle -= 2 * (float)Math.PI;
                    }
                }

                drone.Update();
            }
        }

        private void PlayerDeath(EventPlayerDeath death)
        {
            DeactivateDrones();
        }

        private void RoundEnd(EventRoundEnd end)
        {
            DeactivateDrones();
        }

        public override void PlayerChangingToAnotherRace()
        {
            DeactivateDrones();
            base.PlayerChangingToAnotherRace();
        }

        public override void OnPlayerDisconnected()
        {
            DeactivateDrones();
            base.OnPlayerDisconnected();
        }

        private void DeactivateDrones()
        {
            UnregisterFromDroneScheduler();

            _ultimateEndTimer?.Kill();
            _ultimateEndTimer = null;
            _ultimateOrbitActive = false;

            foreach (var drone in _drones)
            {
                drone.Deactivate();
            }

            _drones.Clear();
        }

        private void RegisterWithDroneScheduler()
        {
            if (!_isRegisteredWithDroneScheduler)
            {
                DroneOwners.Add(this);
                _isRegisteredWithDroneScheduler = true;
            }

            if (_droneScheduler != null)
                return;

            _droneScheduler = UpdateAllDrones;
            WarcraftPlugin.Instance.RegisterListener(_droneScheduler);
        }

        private void UnregisterFromDroneScheduler()
        {
            if (_isRegisteredWithDroneScheduler)
            {
                DroneOwners.Remove(this);
                _isRegisteredWithDroneScheduler = false;
            }

            if (DroneOwners.Count != 0 || _droneScheduler == null)
                return;

            WarcraftPlugin.Instance?.RemoveListener(_droneScheduler);
            _droneScheduler = null;
        }

        internal static void ResetDroneScheduler()
        {
            while (DroneOwners.Count > 0)
            {
                DroneOwners[DroneOwners.Count - 1].DeactivateDrones();
            }

            if (_droneScheduler != null)
            {
                WarcraftPlugin.Instance?.RemoveListener(_droneScheduler);
                _droneScheduler = null;
            }
        }

        #region Trap
        private void DecoyStart(EventDecoyStarted decoy)
        {
            if (decoy.Userid?.Handle != Player?.Handle) return;

            if (WarcraftPlayer.GetAbilityLevel(2) > 0)
            {
                Utilities.GetEntityFromIndex<CDecoyProjectile>(decoy.Entityid)?.RemoveIfValid();
                new SpringTrapEffect(Player, 120, new Vector(decoy.X, decoy.Y, decoy.Z)).Start();
            }
        }

        internal class SpringTrapEffect(CCSPlayerController owner, float duration, Vector trapPosition) : WarcraftEffect(owner, duration, destroyOnDeath: false)
        {
            private CDynamicProp _trap;
            private readonly Vector _trapPosition = trapPosition.Clone();
            private readonly List<CCSPlayerController> _trapTargets = [];

            private bool IsTriggered { get; set; } = false;

            public override void OnStart()
            {
                //trap model (DispatchSpawnWithModel avoids EF_IN_STAGING_LIST minidump stalls)
                _trap = Warcraft.CreateEntityByNameSafe<CDynamicProp>("prop_dynamic");
                if (_trap == null) { Destroy(); return; }
                const string trapModel = "models/anubis/structures/pillar02_base01.vmdl";
                _trap.Teleport(trapPosition.Clone().Add(z: -7), new QAngle(), Vector.Zero);
                _trap.DispatchSpawnWithModel(trapModel, Owner);
                _trap.SetScale(0.5f);
            }

            public override void OnTick()
            {
                if (Owner == null || !Owner.IsValid)
                {
                    Destroy();
                    return;
                }

                if (!IsTriggered)
                {
                    //Find players in trap trigger zone
                    _trapTargets.Clear();
                    foreach (var candidate in PlayerCache.GetPlayers())
                    {
                        if (candidate == null || !candidate.IsAlive() || candidate.AllyOf(Owner))
                            continue;
                        var pawn = candidate.PlayerPawn?.Value;
                        if (pawn == null || !pawn.IsValid || pawn.AbsOrigin == null)
                            continue;

                        if (Warcraft.HorizontalDistance(pawn.AbsOrigin, _trapPosition) <= 90f &&
                            Math.Abs(pawn.AbsOrigin.Z - _trapPosition.Z) <= 120f)
                        {
                            _trapTargets.Add(candidate);
                        }
                    }

                    if (_trapTargets.Count != 0)
                    {
                        IsTriggered = true;
                        TriggerTrap(_trapTargets);
                    }
                }
            }

            private void TriggerTrap(List<CCSPlayerController> playersInTrap)
            {
                if (_trap == null || !_trap.IsValid) return;

                Warcraft.SpawnParticle(_trap.AbsOrigin.Clone().Add(z: 20), "particles/dev/materials_test_puffs.vpcf", 1);
                //Show trap
                _trap.SetColor(Color.FromArgb(255, 255, 255, 255));

                var wcOwner = Owner?.GetWarcraftPlayer();
                var abilityLevel = Math.Max(1, wcOwner?.GetAbilityLevel(2) ?? 1);
                var abilityName = wcOwner?.GetClass()?.GetAbility(2)?.DisplayName ?? "Spring Trap";

                //launch players
                foreach (var player in playersInTrap)
                {
                    var playerPawn = player.PlayerPawn?.Value;
                    if (playerPawn != null && playerPawn.IsValid)
                    {
                        var force = abilityLevel * 500;
                        playerPawn.ApplyVelocity(new Vector(playerPawn.AbsVelocity.X, playerPawn.AbsVelocity.Y, playerPawn.AbsVelocity.Z + force));
                        player.TakeDamage(20, Owner, KillFeedIcon.hammer, abilityName: abilityName, damageKind: DamageKind.AbilityDirect);
                    }
                }

                _trap.EmitSound("security_door.open", volume: 0.7f);
                var trapToRemove = _trap;
                _trap = null;
                WarcraftPlugin.Instance.AddTimer(0.2f, () => trapToRemove?.RemoveIfValid(), TimerFlags.STOP_ON_MAPCHANGE);

                //Clean-up
                this.Destroy();
            }

            public override void OnFinish()
            {
                _trap?.RemoveIfValid(Owner);
                _trap = null;
            }
        }
        #endregion

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;
            if (!TryGetAlivePawn(out var pawn) || pawn.AbsOrigin == null) return;

            StartCooldown(3);
            _ultimateEndTimer?.Kill();

            //Ultimate effect
            var ultEffect = Warcraft.SpawnParticle(pawn.AbsOrigin.Clone().Add(z: 40), "particles/ui/ui_experience_award_innerpoint.vpcf");
            ultEffect?.SetParent(pawn);

            ActivateDrones(_droneUltimateAmount);
            using var debug = DebugTrace.Begin(Player, this);
            debug.Log(DebugCategory.Abilities, "tinker.drone_swarm", _drones.Count > 0 ? "activated" : "failed",
                _drones.Count > 0 ? "drones_active" : "no_drones_spawned", new(Ability: 3, Amount: _drones.Count));
            _ultimateOrbitActive = true;

            // Define the offset for each drone's angle based on its index
            float angleOffsetPerDrone = (2 * (float)Math.PI) / _drones.Count;

            // Initialize the starting angle for each drone
            for (int i = 0; i < _drones.Count; i++)
            {
                _drones[i].Angle = i * angleOffsetPerDrone; // Give each drone a different starting angle
            }

            // End ultimate
            _ultimateEndTimer = WarcraftPlugin.Instance.AddTimer(_ultimateTime, () =>
            {
                _ultimateOrbitActive = false;
                _ultimateEndTimer = null;
                if (Player?.IsValid == true && Player.IsAlive() && Player.GetWarcraftPlayer()?.GetClass() == this && WarcraftPlayer.GetAbilityLevel(0) > 0)
                    ActivateDrones(1);
                else
                    DeactivateDrones();
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }
    }
}
