using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using System.Drawing;
using WarcraftPlugin.Core.Effects;
using System.Collections.Generic;
using System;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using System.Linq;

namespace WarcraftPlugin.Classes
{
    internal class DwarfEngineer : WarcraftClass
    {
        private readonly int _stoneSkinArmorMultiplier = 20;
        private BuildEffect _buildEffect;
        private float _nextPickaxeTime;

        public override string DisplayName => "Dwarf Engineer";

        public override List<string> PreloadResources =>
        [
            "models/props/de_aztec/hr_aztec/aztec_walls/aztec_ground_rock_01_rock_01.vmdl",
            "models/food/fruits/banana01a.vmdl",
            ..BuildEffect.Props.Select(p => p.ModelPath)
        ];

        public override Color DefaultColor => Color.FromArgb(0, 100, 255); //Diamond blue

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Build", "Allows you to build using the builder tool with 3/6/9/12/15 charges."),
            new WarcraftAbility("Pickaxe", "6/12/18/24/30% chance to find grenades when stabbing surfaces."),
            new WarcraftAbility("Stone Skin", "Increase armor by 20/40/60/80/100."),
            new WarcraftCooldownAbility("Goldrush!", "Gain 1000 HP and a speed boost for 10s", 50f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        public override void Register()
        {
            RegisterHooks()
                .Hook<EventWeaponFire>(PlayerShoot)
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventItemEquip>(PlayerItemEquip);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        public override void OnPlayerDisconnected()
        {
            _buildEffect?.Destroy();
            _buildEffect = null;
        }

        public override void PlayerChangingToAnotherRace()
        {
            _buildEffect?.Destroy();
            _buildEffect = null;
            base.PlayerChangingToAnotherRace();
        }

        private void PlayerItemEquip(EventItemEquip equip)
        {
            if (Player == null || !Player.TryGetActiveWeapon(out var activeWeapon))
            {
                _buildEffect?.Destroy();
                _buildEffect = null;
                return;
            }

            if (activeWeapon.GetCustomNameSafe() == Localizer["dwarf_engineer.buildtool"])
            {
                _buildEffect?.Destroy();
                _buildEffect = new BuildEffect(Player);
                _buildEffect.Start();
            }
            else
            {
                _buildEffect?.Destroy();
                _buildEffect = null;
            }
        }

        private void PlayerShoot(EventWeaponFire @event)
        {
            var pawn = Player?.PlayerPawn?.Value;
            if (Player == null || !Player.IsValid || pawn == null || !pawn.IsValid || !Player.PawnIsAlive) return;

            var activeWeapon = pawn.WeaponServices?.ActiveWeapon?.Value;
            if (activeWeapon == null || !activeWeapon.IsValid) return;

            var customName = activeWeapon.AttributeManager?.Item?.CustomName;

            // Mining: chance to find grenades when stabbing surfaces
            if (WarcraftPlayer.GetAbilityLevel(1) > 0 &&
                WeaponTypes.IsKnife(activeWeapon.DesignerName))
            {
                Pickaxe();
            }

            if (customName == Localizer["dwarf_engineer.buildtool"])
            {
                _buildEffect?.SpawnProp();
            }
        }

        private void Pickaxe()
        {
            if (Player == null || !Player.IsValid || !Player.PawnIsAlive)
                return;

            var now = Server.CurrentTime;
            if (_nextPickaxeTime - now > 5f)
                _nextPickaxeTime = 0f;
            if (now < _nextPickaxeTime)
                return;

            var trace = Player.RayTrace();
            if (trace == null)
                return;

            var eyePosition = Player.EyePosition();
            if (eyePosition == null)
                return;

            var isCloseToMineableWall = (trace - eyePosition).Length() < 71;

            if (isCloseToMineableWall)
            {
                _nextPickaxeTime = now + 0.5f;
                var success = Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(1), 30);
                new PickAxeEffect(Player, 10, success, trace).Start();
            }
        }

        public override void OnPlayerSpawned()
        {
            Server.NextFrame(() =>
            {
                if (!Player.IsValid || !Player.IsAlive() || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                var pawn = Player.PlayerPawn.Value;
                if (pawn == null || !pawn.IsValid) return;

                //Dwarf is small
                pawn.SetScale(0.8f);

                //Build tool
                var buildLevel = WarcraftPlayer.GetAbilityLevel(0);
                if (buildLevel > 0)
                {
                    Player.RemoveWeaponBySlot(gear_slot_t.GEAR_SLOT_PISTOL);
                    var builderTool = Player.GiveWeapon<CWeaponFiveSeven>("weapon_fiveseven");
                    if (builderTool != null)
                    {
                        if (builderTool.AttributeManager?.Item != null)
                        {
                            builderTool.AttributeManager.Item.CustomName = Localizer["dwarf_engineer.buildtool"];
                        }
                        builderTool.Clip1 = buildLevel * 3;
                        Warcraft.SafeSetStateChanged(builderTool, "CBasePlayerWeapon", "m_iClip1");
                        builderTool.ReserveAmmo.Clear();
                        Warcraft.SafeSetStateChanged(builderTool, "CBasePlayerWeapon", "m_pReserveAmmo");
                        builderTool.SetColor(Color.Red);
                    }
                }

                //Pickaxe
                if (WarcraftPlayer.GetAbilityLevel(1) > 0)
                {
                    var pickaxe = Player.GetWeaponBySlot(gear_slot_t.GEAR_SLOT_KNIFE);
                    if (pickaxe != null)
                    {
                        pickaxe.SetColor(Color.FromArgb(0, 100, 255));
                        if (pickaxe.AttributeManager?.Item != null)
                        {
                            pickaxe.AttributeManager.Item.CustomName = Localizer["dwarf_engineer.pickaxe"];
                        }
                    }
                }

                //Diamond armor
                if (WarcraftPlayer.GetAbilityLevel(2) > 0)
                {
                    Server.NextFrame(() =>
                    {
                        if (!Player.IsValid || !Player.IsAlive() || Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                        if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                        Player.GiveWeapon<CBasePlayerWeapon>("item_assaultsuit");
                        var armorBonus = WarcraftPlayer.GetAbilityLevel(2) * _stoneSkinArmorMultiplier;
                        Player.SetArmor(100 + armorBonus);
                        Player.PrintToChat($" {ChatColors.Blue}+{armorBonus} armor {ChatColors.Gold}[{GetAbility(2).DisplayName}]");
                    });
                }

                Server.NextFrame(() =>
                {
                    if (!Player.IsValid || !Player.IsAlive() || Player.IsBot) return;
                    if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                    // Dirty fix to ensure color/equip events are processed
                    Player.ExecuteClientCommand("slot3");
                });
            });
        }

        private void PlayerSpawn(EventPlayerSpawn @event) => OnPlayerSpawned();

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            new GoldRushEffect(Player, 10, 1000).Start();
            StartCooldown(3);
        }
    }

    internal class PickAxeEffect(CCSPlayerController owner, float duration, bool success, Vector trace) : WarcraftEffect(owner, duration, onTickInterval: 1f)
    {
        private static readonly string[] MineDrops =
        [
            "weapon_flashbang",
            "weapon_smokegrenade",
            "weapon_hegrenade",
            "weapon_molotov",
            "weapon_decoy"
        ];

        private static readonly List<Color> DropColors =
        [
            Color.Red,
            Color.Green,
            Color.Blue,
            Color.Cyan,
            Color.Yellow,
            Color.Purple,
            Color.Orange,
            Color.DeepPink,
            Color.Gold
        ];

        private CBaseModelEntity _weaponDropEntity;
        private CDynamicProp _junkProp;
        private bool _pickupEnabled;

        public override void OnStart()
        {
            Warcraft.SpawnParticle(trace, "particles/ambient_fx/ambient_sparks_core.vpcf", 1);

            if (success)
            {
                var grenadeName = MineDrops[RandomProvider.Next(MineDrops.Length)];

                var pawn = Owner?.PlayerPawn?.Value;
                if (pawn == null || pawn.WeaponServices == null) { Destroy(); return; }

                // Workaround to spawn grenade, prevent pickup for a moment
                CCSWeaponBase weaponDrop;
                pawn.WeaponServices.PreventWeaponPickup = true;
                try
                {
                    weaponDrop = Owner.GiveWeapon<CCSWeaponBase>(grenadeName);
                }
                finally
                {
                    pawn.WeaponServices.PreventWeaponPickup = false;
                }

                if (weaponDrop == null) { Destroy(); return; }
                weaponDrop.CanBePickedUp = false;

                weaponDrop.SetColor(DropColors[RandomProvider.Next(DropColors.Count)]);

                _weaponDropEntity = weaponDrop;
            }
            else
            {
                // Hide the weapon drop and show junk instead (DispatchSpawnWithModel avoids EF_IN_STAGING_LIST minidump stalls)
                _weaponDropEntity = Warcraft.CreateEntityByNameSafe<CPhysicsPropMultiplayer>("prop_physics_multiplayer");
                if (_weaponDropEntity == null) { Destroy(); return; }
                const string bananaModel = "models/food/fruits/banana01a.vmdl";
                _weaponDropEntity.Collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_WEAPON;
                _weaponDropEntity.Teleport(trace, new QAngle(), Vector.Zero);
                _weaponDropEntity.DispatchSpawnWithModel(bananaModel, Owner);
                _weaponDropEntity.SetColor(Color.FromArgb(0, 0, 0, 0)); // Make it invisible

                _junkProp = Warcraft.CreateEntityByNameSafe<CDynamicProp>("prop_dynamic_override");
                if (_junkProp == null) { Destroy(); return; }
                const string rockModel = "models/props/de_aztec/hr_aztec/aztec_walls/aztec_ground_rock_01_rock_01.vmdl";
                _junkProp.Teleport(_weaponDropEntity.AbsOrigin, new QAngle(), Vector.Zero);
                _junkProp.DispatchSpawnWithModel(rockModel, Owner);
                _junkProp.SetScale(RandomProvider.NextFloat() * 0.3f + 0.2f);
                _junkProp.SetParent(_weaponDropEntity);
            }

            Server.NextFrame(() =>
            {
                if (_weaponDropEntity == null || !_weaponDropEntity.IsValid || Owner?.IsValid != true || !Owner.TryGetAlivePawn(out _))
                    return;

                _weaponDropEntity.Teleport(trace, new QAngle(
                RandomProvider.NextFloat() * 360f,
                RandomProvider.NextFloat() * 360f,
                RandomProvider.NextFloat() * 360f
                ), Warcraft.CalculateTravelVelocity(trace, Owner.EyePosition(), 0.5f));
            });
        }

        public override void OnTick()
        {
            if (_weaponDropEntity == null || !_weaponDropEntity.IsValid) { this.Destroy(); return; }
            if (success)
            {
                if (!_pickupEnabled)
                {
                    if (_weaponDropEntity is CCSWeaponBase weapon)
                        weapon.CanBePickedUp = true;
                    _pickupEnabled = true;
                    Destroy();
                }
            }
            else
            {
                if (_junkProp == null || !_junkProp.IsValid) { Destroy(); return; }
                _junkProp.SetColor(Color.FromArgb(
                    Math.Max(0, _junkProp.Render.A - (int)(255 / Duration)),
                    _junkProp.Render.R,
                    _junkProp.Render.G,
                    _junkProp.Render.B
                ));
            }
        }

        public override void OnFinish()
        {
            if (success)
            {
                if (_weaponDropEntity is CCSWeaponBase weapon && weapon.IsValid)
                    weapon.CanBePickedUp = true;
            }
            else
            {
                _junkProp.RemoveIfValid();
                _weaponDropEntity.RemoveIfValid();
            }
        }
    }

    internal class BuildEffect(CCSPlayerController owner) : WarcraftEffect(owner, onTickInterval: 0.03f)
    {
        internal class Prop
        {
            public string ModelPath { get; set; }
            public Vector Offset { get; set; } = new Vector(0, 0, 0);
            public Vector RotationOffset { get; set; } = new Vector(0, 0, 0);
            public bool EnableGravity { get; set; } = true;
        }

        private const float PropHealthScalingFactor = 100f; //Higher number = less health
        internal static readonly List<Prop> Props =
        [
            //Sloped
            new Prop{ModelPath = "models/props/hr_massive/wood_fence/wood_fence_128.vmdl",
                EnableGravity = false,
                RotationOffset = new Vector(40,0,0),
                Offset = new Vector(0,0,-30)},

            //Vertical
            new Prop{ModelPath = "models/props/hr_massive/wood_fence/wood_fence_128.vmdl",
                EnableGravity = false,
                Offset = new Vector(0,20,-40)},
            new Prop{ModelPath = "models/props/de_dust/hr_dust/dust_crates/dust_crate_style_01_32x32x32.vmdl"},
            new Prop{ModelPath = "models/props/de_dust/dust_rusty_barrel.vmdl" },
            new Prop{ModelPath = "models/props/de_inferno/furniturecouch001a.vmdl"},
            new Prop{ModelPath = "models/de_overpass/stuffed_animals/stuffed_elephant.vmdl"},
            new Prop{ModelPath = "weapons/models/c4/weapon_c4.vmdl", Offset = new (0,0,30)},
        ];

        private int _currentPropIndex = 0;
        private CPhysicsPropOverride _blueprintProp;
        private float _lastActionTick = Server.CurrentTime;
        private float _yawOffset = 0f;
        private string _buildToolName;
        private readonly Vector _scratchForward = new();
        private readonly Vector _scratchRight = new();
        private readonly Vector _scratchUp = new();

        public override void OnStart()
        {
            var pawn = Owner?.PlayerPawn?.Value;
            if (pawn == null) { Destroy(); return; }

            _buildToolName = Localizer["dwarf_engineer.buildtool"];

            Server.NextFrame(() =>
            {
                if (Owner.IsValid)
                {
                    Owner.PrintToChat(" " + Localizer["dwarf_engineer.build.tooltip"]);
                }
            });

            var currentDef = Props[_currentPropIndex];

            _blueprintProp = Warcraft.CreateEntityByNameSafe<CPhysicsPropOverride>("prop_physics_override");
            if (_blueprintProp == null) { Destroy(); return; }

            _blueprintProp.Collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_NEVER;
            _blueprintProp.Teleport(BlueprintPosition(), pawn.GetEyeAngles(), Vector.Zero);
            _blueprintProp.DispatchSpawnWithModel(currentDef.ModelPath, Owner);
            _blueprintProp.AcceptInput("DisableGravity", _blueprintProp, _blueprintProp);
            _blueprintProp.SetColor(Color.FromArgb(150, 255, 255, 255));
        }

        public override void OnTick()
        {
            if (!Owner.IsValid || !Owner.PawnIsAlive) { Destroy(); return; }
            if (_blueprintProp == null || !_blueprintProp.IsValid) { Destroy(); return; }

            Vector velocity = Warcraft.CalculateTravelVelocity(_blueprintProp.AbsOrigin, BlueprintPosition(), 0.1f);
            if (!Owner.TryGetAlivePawn(out var pawn)) { Destroy(); return; }
            var eyeAngles = pawn.GetEyeAngles();
            var currentDef = Props[_currentPropIndex];
            QAngle rotation = new(eyeAngles.X + currentDef.RotationOffset.X, eyeAngles.Y + _yawOffset + currentDef.RotationOffset.Y, eyeAngles.Z + currentDef.RotationOffset.Z);
            _blueprintProp.Teleport(null, rotation, velocity);

            if (_lastActionTick - Server.CurrentTime > 5f)
                _lastActionTick = 0f;

            if (Server.CurrentTime - _lastActionTick >= 0.3f)
            {
                var movement = pawn.MovementServices;
                if (movement != null)
                {
                    ulong buttonState = movement.Buttons.ButtonStates[0];

                    if ((buttonState & (ulong)PlayerButtons.Attack2) != 0)
                    {
                        _lastActionTick = Server.CurrentTime;
                        NextBlueprintProp();
                    }

                    if ((buttonState & (ulong)PlayerButtons.Reload) != 0)
                    {
                        _lastActionTick = Server.CurrentTime;
                        _yawOffset += 20;
                    }
                }
            }

            if (!Owner.TryGetActiveWeapon(out var activeWeapon) || activeWeapon.GetCustomNameSafe() != _buildToolName)
                Destroy();
        }

        public override void OnFinish()
        {
            _blueprintProp.RemoveIfValid();
        }

        private void NextBlueprintProp()
        {
            _yawOffset = 0;
            _currentPropIndex = (_currentPropIndex + 1) % Props.Count;
            _blueprintProp.SetModelTracked(Props[_currentPropIndex].ModelPath, Owner);
            if (Owner.TryGetAlivePawn(out var pawn))
            {
                _blueprintProp.Teleport(BlueprintPosition(), pawn.GetEyeAngles(), new Vector());
            }
        }

        public void SpawnProp()
        {
            Server.NextFrame(() =>
            {
                if (_blueprintProp == null || !_blueprintProp.IsValid) return;
                var currentDef = Props[_currentPropIndex];

                var prop = Warcraft.CreateEntityByNameSafe<CPhysicsPropOverride>("prop_physics_override");
                if (prop == null) return;
                prop.Teleport(_blueprintProp.AbsOrigin, _blueprintProp.AbsRotation, Vector.Zero);
                prop.DispatchSpawnWithModel(currentDef.ModelPath, Owner);

                if (!currentDef.EnableGravity)
                {
                    prop.AcceptInput("DisableMotion", prop, prop);
                }

                Server.NextWorldUpdate(() =>
                {
                    if (prop == null || !prop.IsValid) return;

                    prop.Collision.CollisionAttribute.InteractsAs = 136446081;
                    prop.Collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_PUSHAWAY;
                    Warcraft.SafeSetStateChanged(prop, "CBaseModelEntity", "m_Collision");
                    var propHealth = prop.CollisionBox().Volume / PropHealthScalingFactor;
                    prop.Health = (int)Math.Max(1f, propHealth);
                    prop.TakeDamageFlags = TakeDamageFlags_t.DFLAG_NONE;
                    prop.ExplodeRadius = 1f;
                });
            });
        }

        private Vector BlueprintPosition()
        {
            if (!Owner.TryGetAlivePawn(out var pawn) || pawn.AbsOrigin == null)
                return Vector.Zero;

            var origin = pawn.AbsOrigin;
            var eyeAngles = pawn.GetEyeAngles();
            NativeAPI.AngleVectors(eyeAngles.Handle, _scratchForward.Handle, _scratchRight.Handle, _scratchUp.Handle);

            Vector offset = Props[_currentPropIndex].Offset;
            float forwardDist = 70f + offset.Y;
            float x = origin.X + _scratchForward.X * forwardDist + _scratchRight.X * offset.X + _scratchUp.X * offset.Z;
            float y = origin.Y + _scratchForward.Y * forwardDist + _scratchRight.Y * offset.X + _scratchUp.Y * offset.Z;
            float z = origin.Z + (Owner.EyeHeight() - 20f) + _scratchForward.Z * forwardDist + _scratchRight.Z * offset.X + _scratchUp.Z * offset.Z;

            return new Vector(x, y, z);
        }
    }


    internal class GoldRushEffect(CCSPlayerController owner, float duration, int targetHealth) : WarcraftEffect(owner, duration)
    {
        public override void OnStart()
        {
            if (!TryGetAliveOwnerPawn(out var pawn)) return;
            Warcraft.SpawnParticle(pawn.AbsOrigin, "particles/explosions_fx/bumpmine_detonate_distort.vpcf", 1);
            Owner.AdrenalineSurgeEffect(Duration);
            pawn.SetColor(Color.Gold);
            Owner.EmitSound("BaseGrenade.JumpThrowM", volume: 0.5f);

            var bonus = Math.Max(0, targetHealth - pawn.MaxHealth);
            SetMaxHealthBonus(Owner, bonus, "goldrush");
            SetVelocityMultiplier(Owner, 1.25f, "goldrush");
            RefreshPlayerState(Owner);
            Owner.SetHp(pawn.MaxHealth);
            Owner.Blind(Duration - 5, Color.FromArgb(50, 255, 255, 0));
        }

        public override void OnTick()
        {
            if (!Owner.IsAlive()) return;
        }

        public override void OnFinish()
        {
            if (Owner?.IsValid == true)
            {
                RemoveStateContributions(Owner, "goldrush");
                RefreshPlayerState(Owner);
                Owner.Unblind();
                var finishPawn = Owner.PlayerPawn?.Value;
                if (finishPawn != null && finishPawn.IsValid)
                {
                    finishPawn.HealthShotBoostExpirationTime = 0f;
                    Warcraft.SafeSetStateChanged(finishPawn, "CCSPlayerPawn", "m_flHealthShotBoostExpirationTime");
                }
            }

            if (!TryGetAliveOwnerPawn(out _)) return;
            Owner.GetWarcraftPlayer()?.GetClass()?.SetDefaultAppearance();
        }
    }
}
