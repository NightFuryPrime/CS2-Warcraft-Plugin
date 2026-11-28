using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API;
using System.Drawing;
using System;
using WarcraftPlugin.Helpers;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using WarcraftPlugin.Core;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Models;
using System.Collections.Generic;

namespace WarcraftPlugin.Summons
{
    internal class Drone
    {
        private const string DroneBallModel = "models/props/de_dust/hr_dust/dust_soccerball/dust_soccer_ball001.vmdl";
        private const string DroneTurretModel = "models/tools/bullet_hit_marker.vmdl";

        private CPhysicsPropMultiplayer _drone;
        private CDynamicProp _model;
        private CDynamicProp _turret;
        internal Vector Position { get; set; } = new(70, -70, 90);

        internal bool IsFireRateCooldown { get; set; } = false;
        private readonly float _fireRate = 2f;
        private Timer _fireRateTimer;
        private readonly List<Timer> _shotTimers = [];
        private readonly List<(CCSPlayerController Player, float DistanceSquared)> _scanCandidates = new(32);
        private CBeam _lazerDot;
        private Vector _target;
        private readonly CCSPlayerController _owner;
        private const float ScanRange = 800f;
        private const float ScanInterval = 0.5f;
        private const float TraceStartOffset = 40f;
        private float _nextScanTime;

        internal float Angle { get; set; } = 0f;

        internal static int GetRocketChance(int level)
        {
            return Math.Clamp(level, 0, 5) * 10;
        }

        internal Drone(CCSPlayerController owner, Vector position)
        {
            _owner = owner;
            Position = position;
            Activate();
        }

        private void Activate()
        {
            using var debug = DebugTrace.Begin(_owner);
            Deactivate();
            if (_owner?.IsValid != true)
            {
                PersistentLogger.Error(nameof(Drone), "Skipping drone activation because owner is invalid.");
                return;
            }

            var ownerPawn = _owner.PlayerPawn?.Value;
            if (ownerPawn == null || !ownerPawn.IsValid)
            {
                PersistentLogger.Error(nameof(Drone), $"Skipping drone activation because owner pawn is invalid for '{_owner?.PlayerName}'.");
                return;
            }

            var spawnPosition = _owner.CalculatePositionInFront(Position);

            //Spawn animation
            var droneSpawnAnimation = Warcraft.SpawnParticle(spawnPosition, "particles/ui/ui_electric_gold.vpcf");
            if (droneSpawnAnimation != null)
            {
                droneSpawnAnimation.SetParent(ownerPawn);
            }

            //Create drone physics object (CEntityKeyValues model via DispatchSpawnWithModel avoids both no-model warnings and EF_IN_STAGING_LIST minidump stalls)
            _drone = Utilities.CreateEntityByName<CPhysicsPropMultiplayer>("prop_physics_multiplayer");
            if (_drone == null || !_drone.IsValid)
            {
                PersistentLogger.Error(nameof(Drone), "Failed to create drone physics prop.");
                return;
            }
            _drone.Teleport(spawnPosition, ownerPawn.V_angle, Vector.Zero);
            _drone.DispatchSpawnWithModel(DroneBallModel, _owner);
            _drone.SetColor(Color.FromArgb(0, 255, 255, 255));

            //Create drone body
            _model = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            if (_model == null || !_model.IsValid)
            {
                PersistentLogger.Error(nameof(Drone), "Failed to create drone body prop.");
                Deactivate();
                return;
            }
            _model.Teleport(spawnPosition, new QAngle(175, 30, 0), Vector.Zero);
            _model.DispatchSpawnWithModel(DroneBallModel, _owner);
            _model.SetColor(Color.FromArgb(255, 0, 0, 0));

            //Create drone turret
            _turret = Utilities.CreateEntityByName<CDynamicProp>("prop_dynamic");
            if (_turret == null || !_turret.IsValid)
            {
                PersistentLogger.Error(nameof(Drone), "Failed to create drone turret prop.");
                Deactivate();
                return;
            }
            _turret.Teleport(spawnPosition, new QAngle(0, 310, 0), Vector.Zero);
            _turret.DispatchSpawnWithModel(DroneTurretModel, _owner);
            _turret.SetColor(Color.FromArgb(255, 0, 0, 0));

            //Attach drone turret to body
            _turret.SetParent(_model, offset: new Vector(2, 2, 2), rotation: new QAngle(0, 310, 0));
            PersistentLogger.Breadcrumb(nameof(Drone), "setup", "Applying drone visual setup.", throttleMs: 250);
            _turret.SetScale(0.8f);

            //Attach drone body to physics object
            _model.SetParent(_drone, rotation: new QAngle(175, 30, 0));
            _model.SetScale(0.8f);
        }

        internal void Deactivate()
        {
            using var debug = DebugTrace.Begin(_owner);
            _target = null;

            _lazerDot?.RemoveIfValid();
            _turret?.RemoveIfValid();
            _model?.RemoveIfValid();
            _drone?.RemoveIfValid();
            _lazerDot = null;
            _turret = null;
            _model = null;
            _drone = null;
            foreach (var timer in _shotTimers)
            {
                timer?.Kill();
            }
            _shotTimers.Clear();
            _fireRateTimer?.Kill();
            _fireRateTimer = null;

            IsFireRateCooldown = false;
        }

        internal void Update()
        {
            if (_owner?.IsValid != true)
                return;

            var ownerPawn = _owner.PlayerPawn?.Value;
            if (ownerPawn == null || !ownerPawn.IsValid || ownerPawn.AbsOrigin == null || _drone == null || !_drone.IsValid || _drone.AbsOrigin == null) return;

            var nextDronePosition = _owner.CalculatePositionInFront(Position);
            Vector velocity = Warcraft.CalculateTravelVelocity(_drone.AbsOrigin, nextDronePosition, 0.5f);
            _drone.Teleport(null, ownerPawn.V_angle, velocity);

            //Ensure drone is not stuck
            float droneDistanceToPlayer = (ownerPawn.AbsOrigin - _drone.AbsOrigin).Length();
            if (droneDistanceToPlayer > 500)
                _drone.Teleport(nextDronePosition, ownerPawn.V_angle, Vector.Zero);

            UpdateLaserBeam();

            var now = Server.CurrentTime;
            if (_nextScanTime - now > 5f)
                _nextScanTime = 0f;

            if (!IsFireRateCooldown && now >= _nextScanTime)
            {
                _nextScanTime = now + ScanInterval;
                ScanAndShoot();
            }
        }

        private void UpdateLaserBeam()
        {
            if (_target == null || _turret == null || !_turret.IsValid)
            {
                if (_lazerDot != null)
                {
                    _lazerDot.RemoveIfValid();
                    _lazerDot = null;
                }
                return;
            }

            var startPos = _turret.CalculatePositionInFront(new Vector(0, 30, 2));
            if (_lazerDot == null || !_lazerDot.IsValid)
            {
                _lazerDot = Warcraft.CreateEntityByNameSafe<CBeam>("beam");
                if (_lazerDot == null)
                    return;

                _lazerDot.Render = Color.FromArgb(15, 255, 0, 0);
                _lazerDot.Width = 0.2f;
                _lazerDot.Teleport(startPos, new QAngle(), Vector.Zero);
                _lazerDot.EndPos.X = _target.X;
                _lazerDot.EndPos.Y = _target.Y;
                _lazerDot.EndPos.Z = _target.Z;
                _lazerDot.DispatchSpawn();
                return;
            }

            _lazerDot.Teleport(startPos, null, null);
            _lazerDot.EndPos.X = _target.X;
            _lazerDot.EndPos.Y = _target.Y;
            _lazerDot.EndPos.Z = _target.Z;
            Warcraft.SafeSetStateChanged(_lazerDot, "CBeam", "m_vecEndPos");
        }

        private void ScanAndShoot()
        {
            var ownerPawn = _owner?.PlayerPawn?.Value;
            var wcPlayer = _owner?.GetWarcraftPlayer();
            if (_owner?.IsValid != true || wcPlayer == null || ownerPawn == null || !ownerPawn.IsValid || _turret == null || !_turret.IsValid)
                return;

            _scanCandidates.Clear();
            var turretOrigin = _turret.AbsOrigin;
            var scanRangeSquared = ScanRange * ScanRange;
            foreach (var player in PlayerCache.GetPlayers())
            {
                if (player == null || !player.IsAlive() || player.Handle == _owner.Handle || player.AllyOf(_owner))
                    continue;

                if (WarcraftInvisibilityManager.IsInvisible(player))
                    continue;

                var pawn = player.PlayerPawn?.Value;
                if (pawn == null || !pawn.IsValid)
                    continue;

                var dx = pawn.AbsOrigin.X - turretOrigin.X;
                var dy = pawn.AbsOrigin.Y - turretOrigin.Y;
                var dz = pawn.AbsOrigin.Z - turretOrigin.Z;
                var distanceSquared = dx * dx + dy * dy + dz * dz;
                if (distanceSquared > scanRangeSquared)
                    continue;

                var insertionIndex = _scanCandidates.Count;
                while (insertionIndex > 0 && _scanCandidates[insertionIndex - 1].DistanceSquared > distanceSquared)
                    insertionIndex--;
                _scanCandidates.Insert(insertionIndex, (player, distanceSquared));
            }

            var isRocket = Warcraft.RollChance(GetRocketChance(wcPlayer.GetAbilityLevel(0)));
            foreach (var candidate in _scanCandidates)
            {
                if (TryShootTarget(candidate.Player, isRocket))
                    return;
            }
        }

        internal void EnemySpotted(CCSPlayerController enemy)
        {
            var wcPlayer = _owner?.GetWarcraftPlayer();
            if (_owner?.IsValid != true || wcPlayer == null || enemy == null || !enemy.IsAlive() || enemy.AllyOf(_owner))
                return;
            if (_turret == null || !_turret.IsValid || _turret.AbsOrigin == null || WarcraftInvisibilityManager.IsInvisible(enemy))
                return;

            if (!IsFireRateCooldown)
            {
                var droneLevel = wcPlayer.GetAbilityLevel(0);
                var timesToShoot = droneLevel + 3;

                if (!TryShootTarget(enemy, isRocket: false))
                    return;

                for (var i = 1; i < timesToShoot; i++)
                {
                    bool isLastShot = i == timesToShoot - 1;
                    Timer timer = null;
                    timer = WarcraftPlugin.Instance.AddTimer(0.2f * i, () =>
                    {
                        if (timer != null) _shotTimers.Remove(timer);
                        TryShootTarget(enemy, false);
                        if (isLastShot)
                            _target = null;
                    }, TimerFlags.STOP_ON_MAPCHANGE);
                    _shotTimers.Add(timer);
                }
            }
        }

        private bool TryShootTarget(CCSPlayerController target, bool isRocket = false)
        {
            using var debug = DebugTrace.Begin(_owner);
            var ownerPawn = _owner?.PlayerPawn?.Value;
            if (_owner?.IsValid != true || ownerPawn == null || !ownerPawn.IsValid || _owner.GetWarcraftPlayer() == null)
                return false;

            var targetPawn = target?.PlayerPawn?.Value;
            if (target == null || !target.IsAlive() || targetPawn == null || !targetPawn.IsValid || targetPawn.AbsOrigin == null || WarcraftInvisibilityManager.IsInvisible(target))
            {
                debug.Log(DebugCategory.Abilities, "tinker.drone_shot", "rejected", "target_ineligible", new(Ability: 0));
                _target = null;
                return false;
            }

            if (_turret != null && _turret.IsValid && _turret.AbsOrigin != null)
            {
                if (Warcraft.Distance(_turret.AbsOrigin, targetPawn.AbsOrigin) > ScanRange)
                {
                    debug.Log(DebugCategory.Abilities, "tinker.drone_shot", "rejected", "target_out_of_range", new(Ability: 0));
                    _target = null;
                    return false;
                }

                var turretMuzzle = _turret.CalculatePositionInFront(new Vector(0, 30, 2));
                var targetPoint = targetPawn.EyePosition(-8);
                var traceStart = GetTraceStart(turretMuzzle, targetPoint);
                var trace = RayTracer.TraceLine(traceStart, targetPoint, ignoreEntity: ownerPawn);
                if (trace.Reaches(targetPawn.Handle))
                {
                    debug.Log(DebugCategory.Abilities, "tinker.drone_shot", "selected", "line_of_sight",
                        debug.Includes(DebugCategory.Abilities) ? new(Ability: 0, Target: (int)targetPawn.Index) : default);
                    _target = targetPoint;

                    if (!IsFireRateCooldown)
                    {
                        IsFireRateCooldown = true;
                        _fireRateTimer?.Kill();
                        _fireRateTimer = WarcraftPlugin.Instance.AddTimer(_fireRate, () =>
                        {
                            IsFireRateCooldown = false;
                            _target = null;
                        }, TimerFlags.STOP_ON_MAPCHANGE);
                    }

                    if (isRocket)
                    {
                        FireRocket(turretMuzzle, targetPoint);
                    }
                    else
                    {
                        Shoot(turretMuzzle, target);
                    }
                    return true;
                }
                else
                {
                    debug.Log(DebugCategory.Abilities, "tinker.drone_shot", "rejected",
                        trace.State == RayTracer.TraceState.Failed ? "trace_failed" :
                        trace.HitEntity == nint.Zero ? "blocked_by_wall" : "blocked_by_entity",
                        debug.Includes(DebugCategory.Abilities) ? new(Ability: 0, Target: (int)targetPawn.Index) : default);
                    PersistentLogger.Breadcrumb(nameof(Drone), "los-skip", $"Skipping drone shot after line-of-sight trace: {trace.State}.", throttleMs: 1000);
                    _target = null;
                }
            }

            return false;
        }

#if WC_SMOKETEST
        internal bool? ProbeBlockedShotForSmokeTest(CCSPlayerController target)
        {
            if (_turret?.IsValid != true || !_owner.TryGetAlivePawn(out var ownerPawn) ||
                !target.TryGetAlivePawn(out var targetPawn) || targetPawn.AbsOrigin is not { } initial)
                return null;
            var original = initial.Clone();
            var muzzle = _turret.CalculatePositionInFront(new Vector(0, 30, 2));
            try
            {
                for (var radius = 120; radius <= 540; radius += 60)
                {
                    for (var angle = 0; angle < 360; angle += 15)
                    {
                        var radians = angle * MathF.PI / 180;
                        var point = muzzle.Clone().Add(x: radius * MathF.Cos(radians), y: radius * MathF.Sin(radians));
                        var ground = RayTracer.TraceLine(point.Clone().Add(z: 75), point.Clone().Add(z: -200), targetPawn);
                        if (ground.State != RayTracer.TraceState.Hit || ground.End is not { } floor)
                            continue;
                        var eye = floor.Clone().Add(z: 55);
                        if (RayTracer.TraceLine(floor.Clone().Add(z: 4), eye, targetPawn).State != RayTracer.TraceState.Clear)
                            continue;
                        var forecast = RayTracer.TraceLine(GetTraceStart(muzzle, eye), eye, ownerPawn);
                        if (forecast.State != RayTracer.TraceState.Hit || forecast.HitEntity != nint.Zero)
                            continue;
                        targetPawn.Teleport(floor.Clone().Add(z: 2), null, Vector.Zero);
                        var targetPoint = targetPawn.EyePosition(-8);
                        var observed = RayTracer.TraceLine(GetTraceStart(muzzle, targetPoint), targetPoint, ownerPawn);
                        if (observed.State == RayTracer.TraceState.Hit && observed.HitEntity == nint.Zero)
                            return TryShootTarget(target);
                        targetPawn.Teleport(original, null, Vector.Zero);
                    }
                }
                return null;
            }
            finally
            {
                if (targetPawn.IsValid)
                    targetPawn.Teleport(original, null, Vector.Zero);
            }
        }
#endif

        private static Vector GetTraceStart(Vector muzzle, Vector targetPoint)
        {
            var dx = targetPoint.X - muzzle.X;
            var dy = targetPoint.Y - muzzle.Y;
            var dz = targetPoint.Z - muzzle.Z;
            var length = MathF.Max(1f, MathF.Sqrt(dx * dx + dy * dy + dz * dz));

            return muzzle.Clone().Add(
                x: dx / length * TraceStartOffset,
                y: dy / length * TraceStartOffset,
                z: dz / length * TraceStartOffset);
        }

        private void Shoot(Vector muzzle, CCSPlayerController target)
        {
            var wcPlayer = _owner?.GetWarcraftPlayer();
            if (_turret == null || !_turret.IsValid || wcPlayer == null || _owner?.IsValid != true)
                return;

            //particle effect from turret
            Warcraft.SpawnParticle(muzzle, "particles/weapons/cs_weapon_fx/weapon_muzzle_flash_assaultrifle.vpcf", 1);
            _turret.EmitSound("Weapon_M4A1.Silenced");

            //dodamage to target
            var damage = Math.Max(1, wcPlayer.GetAbilityLevel(0));
            target.TakeDamage(damage, _owner, KillFeedIcon.controldrone);
        }

        private void FireRocket(Vector muzzle, Vector endPos)
        {
            if (_turret == null || !_turret.IsValid || _owner?.IsValid != true)
                return;

            var ownerPawn = _owner.PlayerPawn?.Value;
            if (ownerPawn == null || !ownerPawn.IsValid)
                return;

            PersistentLogger.Breadcrumb(nameof(Drone), "rocket", "Firing drone rocket.", throttleMs: 250);
            var rocket = Utilities.CreateEntityByName<CHEGrenadeProjectile>("hegrenade_projectile");
            if (rocket == null || !rocket.IsValid)
                return;

            Vector velocity = Warcraft.CalculateTravelVelocity(_turret.AbsOrigin, endPos, 1);

            rocket.Teleport(muzzle, rocket.AbsRotation, velocity);
            if (_owner.PlayerPawn != null && _owner.PlayerPawn.IsValid)
            {
                rocket.Thrower.Raw = _owner.PlayerPawn.Raw;
                Schema.SetSchemaValue(rocket.Handle, "CBaseGrenade", "m_hThrower", _owner.PlayerPawn.Raw); //Fixes killfeed
            }
            rocket.DispatchSpawn();
            if (_owner.PlayerPawn != null && _owner.PlayerPawn.IsValid)
            {
                rocket.Thrower.Raw = _owner.PlayerPawn.Raw;
                Schema.SetSchemaValue(rocket.Handle, "CBaseGrenade", "m_hThrower", _owner.PlayerPawn.Raw); //Fixes killfeed
            }

            //Rocket popping out the tube
            Warcraft.SpawnParticle(rocket.AbsOrigin, "particles/explosions_fx/explosion_hegrenade_smoketrails.vpcf", 1);
            rocket.EmitSound("Weapon_Nova.Pump", volume: 0.5f);

            rocket.AcceptInput("InitializeSpawnFromWorld", ownerPawn);
            _owner.GetWarcraftPlayer()?.GetClass()?.SetKillFeedIcon(KillFeedIcon.controldrone);

            rocket.Damage = 40;
            rocket.DmgRadius = 200;
            rocket.DetonateTime = Server.CurrentTime + 1.5f;
        }
    }
}
