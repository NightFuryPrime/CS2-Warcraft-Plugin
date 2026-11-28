using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using g3;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Events.ExtendedEvents;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Models;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace WarcraftPlugin.Classes
{
    internal class Ranger : WarcraftClass
    {
        private const string TrapIndicatorParticle = "particles/ui/ui_gameplay_ring.vpcf";
        public override string DisplayName => "Ranger";
        public override Color DefaultColor => Color.Green;

        public override List<string> PreloadResources => [TrapIndicatorParticle];

        private List<IWarcraftAbility> _abilities;

        public override List<IWarcraftAbility> Abilities => _abilities ??=
        [
            new WarcraftCooldownAbility("Light footed", "Nimbly perform a dash in midair, cooldown decreases from 18s to 3.6s as you level up.", () => 18f / Math.Max(1, WarcraftPlayer?.GetAbilityLevel(0) ?? 1)),
            new WarcraftAbility("Ensnare trap", "Place a trap by throwing a decoy that deals 10/20/30/40/50 damage on trigger."),
            new WarcraftAbility("Marksman", "Deal 2/4/6/8/10 bonus damage with scoped weapons."),
            new WarcraftCooldownAbility("Arrowstorm", "Ping a point to rain arrows for 10s, hurting and slowing foes", 50f)
        ];

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventDecoyStarted>(DecoyStart, HookMode.Post)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventPlayerSpawn>(OnPlayerSpawn);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override void OnPlayerSpawned()
        {
            // Start dash passive listener
            new DashPassiveEffect(Player).Start();

            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                Warcraft.NextFrameIfAlive(Player, (player, _) =>
                {
                    if (player.GetWarcraftPlayer()?.GetClass() is not Ranger || player.GetWarcraftPlayer().GetAbilityLevel(1) <= 0)
                        return;

                    var decoy = player.GiveWeapon<CDecoyGrenade>("weapon_decoy");
                    if (decoy?.AttributeManager?.Item != null)
                    {
                        decoy.AttributeManager.Item.CustomName = Localizer["ranger.ability.1"];
                    }
                });
            }
        }

        private void OnPlayerSpawn(EventPlayerSpawn @event) => OnPlayerSpawned();

        private void PlayerHurtOther(EventPlayerHurtOther @event)
        {
            var attacker = @event.Attacker;
            var victim = @event.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive()) return;
            if (victim.AllyOf(Player) || Warcraft.SuppressesWeaponOnHitProcs || @event.DmgHealth <= 0) return;

            var markmansLevel = WarcraftPlayer.GetAbilityLevel(2);

            if (markmansLevel > 0 && WeaponTypes.IsSniper(@event.Weapon))
            {
                @event.AddBonusDamage(markmansLevel * 2, abilityName: GetAbility(2).DisplayName);
                if (victim.TryGetAlivePawn(out var victimPawn) && victimPawn.AbsOrigin != null)
                {
                    Warcraft.SpawnParticle(victimPawn.AbsOrigin.Clone().Add(z: 60), "particles/maps/de_overpass/chicken_impact_burst2.vpcf");
                }
            }
        }

        #region Dash
        internal class DashPassiveEffect(CCSPlayerController owner) : WarcraftEffect(owner, 999999, onTickInterval: 0.1f)
        {
            private float _gracePeriod = 0.2f;
            private float _spawnTime;
            private bool _wasOnGround = true;
            private int _jumps;
            private int _jumpReleasedTicks = 10;

            public override void OnStart()
            {
                _spawnTime = Server.CurrentTime;
            }

            public override void OnTick()
            {
                if (!Owner.IsAlive()) return;
                if (Server.CurrentTime < _spawnTime)
                    _spawnTime = Server.CurrentTime;

                var pawn = Owner.PlayerPawn?.Value;
                var movement = pawn?.MovementServices as CCSPlayer_MovementServices;
                var ranger = Owner.GetWarcraftPlayer()?.GetClass() as Ranger;

                if (pawn == null || movement == null || ranger == null || ranger.WarcraftPlayer == null) return;

                var buttons = Owner.Buttons;
                bool jumpPressed = buttons.HasFlag(PlayerButtons.Jump) ||
                                  (movement.QueuedButtonChangeMask & (ulong)PlayerButtons.Jump) != 0;
                bool isOnGround = pawn.GroundEntity != null && pawn.GroundEntity.IsValid;

                if (_wasOnGround && !isOnGround && jumpPressed)
                    _jumps = 0;
                else if (isOnGround)
                    _jumps = 0;
                else if (!isOnGround &&
                         jumpPressed &&
                         _jumps < 1 &&
                         _jumpReleasedTicks >= 3 &&
                         Server.CurrentTime > _spawnTime + _gracePeriod)
                {
                    if (ranger.WarcraftPlayer.GetAbilityLevel(0) > 0 && ranger.IsAbilityReady(0))
                    {
                        _jumps++;
                        ranger.Dash(pawn, (ulong)buttons);
                        ranger.StartCooldown(0);
                    }
                }

                _wasOnGround = isOnGround;
                _jumpReleasedTicks = jumpPressed ? 0 : _jumpReleasedTicks + 1;
            }

            public override void OnFinish()
            {
                // No specific cleanup needed for passive dash listener
            }
        }

        internal void Dash(CCSPlayerPawn pawn, ulong buttonState)
        {
            using var debug = DebugTrace.Begin(Player, this);
            var eye = pawn.GetEyeAngles();
            var directionAngle = new QAngle(eye.X, eye.Y, eye.Z);
            directionAngle.Y +=
                        (buttonState & (ulong)PlayerButtons.Back) != 0 ? 180 :
                        (buttonState & (ulong)PlayerButtons.Moveleft) != 0 ? 90 :
                        (buttonState & (ulong)PlayerButtons.Moveright) != 0 ? -90 : 0;

            var directionVec = new Vector();
            NativeAPI.AngleVectors(directionAngle.Handle, directionVec.Handle, nint.Zero, nint.Zero);

            if (directionVec.Z < 0.275) directionVec.Z = 0.275f;

            directionVec *= 800; // Increased force slightly

            pawn.ApplyVelocity(directionVec);
            debug.Log(DebugCategory.Abilities, "ranger.nimble_dash", "activated", "launch_requested", new(Ability: 0));
            Player.EmitSound("Default.WalkJump", volume: 0.5f);
            Player.PrintToChat($" {Localizer["ranger.dash.active"]}");
        }

        #endregion
        #region Trap
        private void DecoyStart(EventDecoyStarted decoy)
        {
            if (decoy.Userid?.Handle != Player?.Handle) return;
            using var debug = DebugTrace.Begin(Player, this);

            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                var projectile = Utilities.GetEntityFromIndex<CDecoyProjectile>(decoy.Entityid);
                if (projectile == null)
                {
                    debug.Log(DebugCategory.Abilities, "ranger.trap", "rejected", "projectile_missing", new(Ability: 1));
                    return;
                }

                new EnsnaringTrapEffect(Player, 20, projectile, new Vector(decoy.X, decoy.Y, decoy.Z)).Start();
            }
        }
        #endregion

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;
            if (!TryGetAlivePawn(out _)) return;

            var target = GetArrowStormTarget();
            using var debug = DebugTrace.Begin(Player, this);
            if (debug.Includes(DebugCategory.Abilities))
                debug.Log(DebugCategory.Abilities, "ranger.arrowstorm", "selected", "storm_center",
                    new(Ability: 3, X: target.X, Y: target.Y, Z: target.Z));
            StartCooldown(3);
            new ArrowStormEffect(Player, 10, target).Start();
        }

        private Vector GetArrowStormTarget()
        {
            if (!TryGetAlivePawn(out var pawn))
                return new Vector();

            var target = Player.RayTrace();
            if (target == null)
            {
                var forward = Warcraft.GetForwardVector(pawn.GetEyeAngles());
                target = Player.EyePosition().Clone().Add(
                    x: forward.X * 1000f,
                    y: forward.Y * 1000f,
                    z: forward.Z * 1000f);
            }

            // Start the ground snap just above the view-ray hit (+8 units) rather than +160 units so casting
            // Arrowstorm indoors or under bridges (e.g. de_dust2 CT spawn) never snaps onto the roof above.
            var ground = Warcraft.RayTrace(target.Clone().Add(z: 8), target.Clone().Add(z: -1000));
            return ground ?? target;
        }

        internal class EnsnaringTrapEffect(CCSPlayerController owner, float duration, CDecoyProjectile decoyProjectile, Vector trapPosition) : WarcraftEffect(owner, duration, destroyOnDeath: false)
        {
            private readonly Vector _trapPosition = trapPosition.Clone();
            private readonly CDecoyProjectile _decoyProjectile = decoyProjectile;
            private CParticleSystem _trapIndicator;
            private Box3d _triggerZone;
            private readonly List<CCSPlayerController> _snaredPlayers = [];
            private Timer _cleanupTimer;

            private bool IsTriggered { get; set; } = false;

            public override void OnStart()
            {
                if (_decoyProjectile != null && _decoyProjectile.IsValid)
                {
                    _decoyProjectile.MoveType = MoveType_t.MOVETYPE_NONE;
                    Schema.SetSchemaValue(_decoyProjectile.Handle, "CBaseEntity", "m_nActualMoveType", (byte)MoveType_t.MOVETYPE_NONE);
                    Warcraft.SafeSetStateChanged(_decoyProjectile, "CBaseEntity", "m_MoveType");
                    _decoyProjectile.Teleport(_trapPosition, _decoyProjectile.AbsRotation, Vector.Zero);
                    var collision = _decoyProjectile.Collision;
                    if (collision != null)
                    {
                        collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_PASSABLE_DOOR;
                        collision.SolidType = SolidType_t.SOLID_NONE;
                        Warcraft.SafeSetStateChanged(_decoyProjectile, "CBaseModelEntity", "m_Collision");
                    }

                    Schema.SetSchemaValue(_decoyProjectile.Handle, "CBaseEntity", "m_nNextThinkTick", -1);
                    Schema.SetSchemaValue(_decoyProjectile.Handle, "CDecoyProjectile", "m_shotsRemaining", 0);
                    Schema.SetSchemaValue(_decoyProjectile.Handle, "CDecoyProjectile", "m_fExpireTime", Server.CurrentTime + Duration + 1);
                }

                _trapIndicator = Warcraft.SpawnParticle(_trapPosition.Clone().Add(z: 8), TrapIndicatorParticle, Duration);
                _triggerZone = Warcraft.CreateBoxAroundPoint(_trapPosition, 100, 100, 100);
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
                    var players = PlayerCache.GetPlayers();
                    var playersInHurtZone = players.Where(x =>
                    {
                        if (!x.IsAlive() || x.AllyOf(Owner)) return false;
                        var pawn = x.PlayerPawn?.Value;
                        return pawn?.AbsOrigin != null && _triggerZone.Contains(pawn.AbsOrigin.Clone().Add(z: 20));
                    }).ToList();

                    if (playersInHurtZone.Count != 0)
                    {
                        TriggerTrap(playersInHurtZone);
                        IsTriggered = true;
                    }
                }
            }

            private void TriggerTrap(List<CCSPlayerController> playersInTrap)
            {
                Duration = MathF.Max(Duration, 3.2f);
                RemainingDuration = MathF.Max(RemainingDuration, 3.2f);
                Warcraft.SpawnParticle(_trapPosition.Clone().Add(z: 20), "particles/explosions_fx/explosion_hegrenade_water_ripple.vpcf", 1);
                _decoyProjectile?.RemoveIfValid();
                _trapIndicator?.RemoveIfValid();
                _trapIndicator = null;

                var abilityLevel = Math.Max(1, Owner?.GetWarcraftPlayer()?.GetAbilityLevel(1) ?? 1);
                var ownerName = Owner?.GetRealPlayerName() ?? string.Empty;

                foreach (var player in playersInTrap)
                {
                    var pawn = player.PlayerPawn?.Value;
                    var movement = pawn?.MovementServices;
                    if (pawn == null || movement == null) continue;
                    _snaredPlayers.Add(player);

                    player.TakeDamage(abilityLevel * 10, Owner, KillFeedIcon.tripwirefire, damageKind: DamageKind.AbilityDirect);
                    if (!player.IsAlive() || !pawn.IsValid)
                        continue;

                    pawn.ApplyVelocity(new Vector(pawn.AbsVelocity.X, pawn.AbsVelocity.Y, pawn.AbsVelocity.Z + 600));

                    // Apply slow
                    SetVelocityMultiplier(player, 0f, $"trap-{player.Handle}");
                    SetMaxSpeedMultiplier(player, 20f / Math.Max(movement.Maxspeed, 1f), $"trap-{player.Handle}");
                    RefreshPlayerState(player);
                    Warcraft.SpawnParticle(player.CalculatePositionInFront(10, 60), "particles/blood_impact/blood_impact_basic.vpcf");
                    player.PrintToChat($" {Localizer["ranger.trappedby", ownerName]}");
                    if (Owner?.IsValid == true)
                    {
                        Owner.PrintToChat($" {Localizer["ranger.trapowner", player.GetRealPlayerName()]}");
                    }
                }

                //Clean-up
                _cleanupTimer?.Kill();
                _cleanupTimer = WarcraftPlugin.Instance.AddTimer(3f, () =>
                {
                    _cleanupTimer = null;
                    foreach (var player in playersInTrap)
                    {
                        RestorePlayerMovement(player);
                    }
                    this.Destroy();
                }, TimerFlags.STOP_ON_MAPCHANGE);
            }

            public override void OnFinish()
            {
                _cleanupTimer?.Kill();
                _cleanupTimer = null;
                _decoyProjectile?.RemoveIfValid();
                _trapIndicator?.RemoveIfValid();
                _trapIndicator = null;
                RestoreAllSnaredPlayers();
            }

            private void RestoreAllSnaredPlayers()
            {
                foreach (var snared in _snaredPlayers.ToArray())
                {
                    RestorePlayerMovement(snared);
                }
                _snaredPlayers.Clear();
            }

            private void RestorePlayerMovement(CCSPlayerController player)
            {
                if (player == null || !player.IsValid) return;
                RemoveStateContributions(player, $"trap-{player.Handle}");
                RefreshPlayerState(player);
                _snaredPlayers.RemoveAll(x => x?.Handle == player.Handle);
            }
        }

        internal class ArrowStormEffect(CCSPlayerController owner, float duration, Vector stormpos) : WarcraftEffect(owner, duration)
        {
            private readonly int _stormHeight = 150;
            private readonly int _stormArea = 280;
            private readonly int _arrowsPerVolley = 4;
            private readonly Vector _stormPos = stormpos.Clone();
            private Box3d _arrowSpawnBox;
            private float _effectiveHeight = 150f;
            private readonly List<(Timer Timer, CHEGrenadeProjectile Arrow)> _pendingArrows = [];

            public override void OnStart()
            {
                _effectiveHeight = _stormHeight;
                var ceilingCheck = RayTracer.TraceLine(_stormPos.Clone().Add(z: 16f), _stormPos.Clone().Add(z: _stormHeight + 25f));
                if (ceilingCheck.State == RayTracer.TraceState.Hit && ceilingCheck.End != null)
                {
                    _effectiveHeight = Math.Max(45f, (ceilingCheck.End.Z - _stormPos.Z) - 28f);
                }

                var spawnBoxPoint = _stormPos.With(z: _stormPos.Z + _effectiveHeight);
                _arrowSpawnBox = Warcraft.CreateBoxAroundPoint(spawnBoxPoint, _stormArea, _stormArea, 40);

                Owner.EmitSound("UI.DeathMatch.Dominating", volume: 0.5f);
            }

            public override void OnTick()
            {
                if (Owner == null || !Owner.IsValid)
                {
                    Destroy();
                    return;
                }

                Warcraft.SpawnParticle(_arrowSpawnBox.Center.ToVector().Add(z: 20), "particles/explosions_fx/explosion_hegrenade_water_ripple.vpcf", 1);

                HurtPlayersInside();

                for (int i = 0; i < _arrowsPerVolley; i++)
                {
                    SpawnArrow();
                }
            }

            private void HurtPlayersInside()
            {
                foreach (var player in PlayerCache.GetPlayers())
                {
                    if (!player.IsAlive() || player.AllyOf(Owner)) continue;
                    var pawn = player.PlayerPawn?.Value;
                    if (pawn?.AbsOrigin == null) continue;

                    var horizontalDistance = Warcraft.HorizontalDistance(pawn.AbsOrigin, _stormPos);
                    var verticalOffset = pawn.AbsOrigin.Z - _stormPos.Z;
                    if (horizontalDistance > _stormArea / 2f || verticalOffset < -20f || verticalOffset > _effectiveHeight)
                        continue;

                    player.TakeDamage(4, Owner, KillFeedIcon.flair0, damageKind: DamageKind.AbilityDirect);
                    if (player.IsAlive())
                    {
                        ArrowStormSlowEffect.ApplyOrRefresh(Owner, player, 0.35f);
                        Warcraft.SpawnParticle(player.CalculatePositionInFront(10, 60), "particles/blood_impact/blood_impact_basic.vpcf");
                    }
                }
            }

            private void SpawnArrow()
            {
                //Calculate new arrow pos
                var arrowSpawn = _arrowSpawnBox.GetRandomPoint();
                //Spawn arrow (intentionally Teleport -> DispatchSpawn -> SetModel on CHEGrenadeProjectile so CBaseGrenade::Spawn does not reset custom model)
                var arrow = Warcraft.CreateEntityByNameSafe<CHEGrenadeProjectile>("hegrenade_projectile");
                if (arrow == null) return;
                arrow.DetonateTime = float.MaxValue;
                arrow.Damage = 0;
                arrow.DmgRadius = 0;
                arrow.Teleport(arrowSpawn, new QAngle(z: -90), Vector.Zero);
                arrow.DispatchSpawn();
                arrow.DetonateTime = float.MaxValue;
                arrow.SetModelTracked("models/tools/bullet_hit_marker.vmdl", Owner);
                arrow.SetColor(Color.FromArgb(255, 45, 25, 25));
                arrow.SetScale(0.5f);

                if (arrow.Collision != null)
                {
                    arrow.Collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_NEVER;
                    arrow.Collision.SolidFlags = 12;
                    arrow.Collision.SolidType = SolidType_t.SOLID_VPHYSICS;
                }

                if (Owner?.IsValid == true && Owner.PlayerPawn != null)
                {
                    Schema.SetSchemaValue(arrow.Handle, "CBaseGrenade", "m_hThrower", Owner.PlayerPawn.Raw); //Fixes killfeed
                }

                //Cleanup
                (Timer Timer, CHEGrenadeProjectile Arrow) entry = default;
                entry = (WarcraftPlugin.Instance.AddTimer(0.6f, () =>
                {
                    arrow?.RemoveIfValid();
                    _pendingArrows.Remove(entry);
                }, TimerFlags.STOP_ON_MAPCHANGE), arrow);
                _pendingArrows.Add(entry);
            }

            public override void OnFinish()
            {
                for (int i = _pendingArrows.Count - 1; i >= 0; i--)
                {
                    var (timer, arrow) = _pendingArrows[i];
                    timer?.Kill();
                    arrow?.RemoveIfValid();
                }
                _pendingArrows.Clear();
            }
        }

        internal sealed class ArrowStormSlowEffect(CCSPlayerController owner, CCSPlayerController victim, float duration)
            : WarcraftEffect(owner, duration, destroyOnDeath: false, onTickInterval: 0f)
        {
            private readonly CCSPlayerController _victim = victim;

            internal static void ApplyOrRefresh(CCSPlayerController owner, CCSPlayerController victim, float duration)
            {
                var effects = WarcraftPlugin.Instance?.EffectManager?.GetEffects();
                if (effects != null)
                {
                    for (int i = 0; i < effects.Count; i++)
                    {
                        if (effects[i] is ArrowStormSlowEffect existing && !existing.IsRemoved && existing._victim?.Handle == victim?.Handle)
                        {
                            existing.Duration = duration;
                            existing.RemainingDuration = MathF.Max(existing.RemainingDuration, duration);
                            return;
                        }
                    }
                }

                new ArrowStormSlowEffect(owner, victim, duration).Start();
            }

            public override void OnStart()
            {
                if (!_victim.TryGetAlivePawn(out _)) return;
                SetVelocityMultiplier(_victim, 0f, "arrowstorm");
                RefreshPlayerState(_victim);
            }

            public override void OnTick() { }

            public override void OnFinish()
            {
                if (_victim?.IsValid == true)
                {
                    RemoveStateContributions(_victim, "arrowstorm");
                    RefreshPlayerState(_victim);
                }
            }
        }
    }
}
