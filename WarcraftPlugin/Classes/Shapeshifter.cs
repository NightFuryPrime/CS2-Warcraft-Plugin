using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using WarcraftPlugin.Diagnostics;
using WarcraftPlugin.Helpers;
using WarcraftPlugin.Models;
using static CounterStrikeSharp.API.Core.Listeners;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;

namespace WarcraftPlugin.Classes
{
    internal class Shapeshifter : WarcraftClass
    {
        public override string DisplayName => "Shapeshifter";
        public override Color DefaultColor => Color.Pink;
        public override bool AppliesDefaultModel => true;
        public override List<string> PreloadResources => Props;

        private bool _isShapeshifted = false;
        private bool _isDisguised = false;
        private CDynamicProp _playerShapeshiftProp;
        private CDynamicProp _cameraProp;
        private OnTick? _updateCameraListener;
        private readonly record struct SavedWeaponState(string WeaponName, int Clip1, int ReserveAmmo);
        private readonly List<SavedWeaponState> _weaponList = [];
        private bool _hadKnifeBeforeShift;
        private static readonly HashSet<Shapeshifter> _activeInstances = new();

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Adaptive Disguise", "8/16/24/32/40% chance to spawn disguised as an enemy."),
            new WarcraftAbility("Doppelganger", "Create a temporary inanimate clone of yourself, lasting 5/10/15/20/25 seconds."),
            new WarcraftAbility("Imposter syndrom", "20/40/60/80/100% chance to be notified when revealed by enemies on radar."),
            new WarcraftCooldownAbility("Morphling", "Transform into an unassuming object.", 20f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        public override void Register()
        {
            _activeInstances.Add(this);
            RegisterAbilities()
                .Bind(3, Ultimate);

            RegisterHooks()
                .Hook<EventWeaponFire>(PlayerShoot)
                .Hook<EventPlayerHurt>(PlayerHurt)
                .Hook<EventPlayerDeath>(PlayerDeath)
                .Hook<EventRoundEnd>(RoundEnd)
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventDecoyStarted>(DecoyStart);
        }

        internal static void CleanupAllCameras()
        {
            foreach (var instance in _activeInstances.ToArray())
            {
                instance.BreakTransformation();
            }
            _activeInstances.Clear();
        }

        public override void SetDefaultAppearance()
        {
            if (_isDisguised || _isShapeshifted)
                return;

            base.SetDefaultAppearance();
        }

        private void DecoyStart(EventDecoyStarted decoy)
        {
            if (decoy.Userid == null || Player == null || !Player.IsValid || decoy.Userid.Handle != Player.Handle)
                return;

            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                Utilities.GetEntityFromIndex<CDecoyProjectile>(decoy.Entityid)?.RemoveIfValid();
                new CloneDecoyEffect(Player, 5 * WarcraftPlayer.GetAbilityLevel(1), new Vector(decoy.X, decoy.Y, decoy.Z)).Start();
            }
        }

        public override void OnPlayerSpawned()
        {
            RunWhenPawnReady(() =>
            {
                var pawn = Player.PlayerPawn?.Value;
                if (pawn == null) return;

                var skeleton = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance();
                var initialPlayerModel = skeleton?.ModelState?.ModelName;
                using var debug = DebugTrace.Begin(Player, this);
                if (debug.Includes(DebugCategory.Models))
                    debug.Log(DebugCategory.Models, "shapeshifter.default_model", "observed", "pawn_model",
                        new(ObservedModel: Warcraft.ModelAsset(initialPlayerModel)));
                if (Player.Team == CsTeam.CounterTerrorist)
                    DefaultModel.CTModel = initialPlayerModel;
                else
                    DefaultModel.TModel = initialPlayerModel;

                BreakTransformation();

                if (WarcraftPlayer.GetAbilityLevel(0) > 0 && Warcraft.RollAbilityCheck(WarcraftPlayer.GetAbilityLevel(0), 40))
                {
                    Disguise();
                }

                if (WarcraftPlayer.GetAbilityLevel(1) > 0)
                {
                    var decoy = Player.GiveWeapon<CDecoyGrenade>("weapon_decoy");
                    if (decoy?.AttributeManager?.Item != null)
                    {
                        decoy.AttributeManager.Item.CustomName = Localizer["shapeshifter.ability.1"];
                    }
                }

                if (WarcraftPlayer.GetAbilityLevel(2) > 0)
                    new ImposterSyndromEffect(Player, 1).Start();
            });
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void Disguise()
        {
            if (Player == null || !Player.IsValid || !Player.IsAlive()) return;
            var teamToDisguise = Player.Team == CsTeam.CounterTerrorist ? CsTeam.Terrorist : CsTeam.CounterTerrorist;
            var enemyplayer = PlayerCache.GetPlayers().FirstOrDefault(x => x != null && x.IsValid && x.Team == teamToDisguise && x.IsAlive());

            if (enemyplayer == null)
            {
                Player.PrintToChat(" " + Localizer["shapeshifter.disguise.failed"]);
                return;
            }

            RunWhenPawnReady(() =>
            {
                if (Player == null || !Player.IsValid || !Player.IsAlive() || !enemyplayer.IsValid) return;
                var pawn = Player.PlayerPawn?.Value;
                if (pawn == null || !pawn.IsValid) return;

                pawn.SetColor(Color.White);

                var modelName = enemyplayer.PlayerPawn?.Value?.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState?.ModelName;
                if (!string.IsNullOrEmpty(modelName))
                {
                    pawn.SetModelTracked(modelName, Player);
                }
                else
                {
                    using var debug = DebugTrace.Begin(Player, this);
                    debug.Log(DebugCategory.Models, "shapeshifter.disguise", "rejected", "missing_model");
                    Player.PrintToChat(" " + Localizer["shapeshifter.disguise.failed"]);
                    return;
                }

                Player.PrintToChat(" " + Localizer["shapeshifter.disguise", teamToDisguise]);
                Player.EmitSound("UI.ArmsRace.FinalKill_Tone", volume: 0.5f);
                _isDisguised = true;
            });
        }

        private void PlayerHurt(EventPlayerHurt hurt)
        {
            if (_isShapeshifted)
                UnShapeshift();
        }

        private void RoundEnd(EventRoundEnd end)
        {
            BreakTransformation();
        }

        private void PlayerDeath(EventPlayerDeath death)
        {
            BreakTransformation();
        }

        public override void OnPlayerDisconnected()
        {
            _activeInstances.Remove(this);
            BreakTransformation();
        }

        public override void PlayerChangingToAnotherRace()
        {
            _activeInstances.Remove(this);
            BreakTransformation();
            base.PlayerChangingToAnotherRace();
        }

        private void PlayerShoot(EventWeaponFire fire)
        {
            BreakTransformation();
        }

        private void BreakTransformation()
        {
            if (_isShapeshifted)
            {
                UnShapeshift();
            }
            else if (_isDisguised)
            {
                UnDisguise();
            }
        }

        private void UnDisguise()
        {
            _isDisguised = false;
            if (Player == null || !Player.IsValid) return;

            var pawn = Player.PlayerPawn?.Value;
            if (pawn != null && pawn.IsValid)
            {
                SetDefaultAppearance();
            }

            Player.PrintToChat(" " + Localizer["shapeshifter.disguise.revealed"]);
        }

        private void UnShapeshift()
        {
            _isShapeshifted = false;
            _playerShapeshiftProp?.RemoveIfValid(Player);
            _playerShapeshiftProp = null;

            if (Player != null && Player.IsValid)
            {
                var pawn = Player.PlayerPawn?.Value;
                if (pawn != null && pawn.IsValid)
                {
                    SetDefaultAppearance();
                }
            }

            //unattach camera & listener
            UnhookCamera();
            WeaponRestore();
        }

        private void UnhookCamera()
        {
            if (_updateCameraListener != null)
            {
                WarcraftPlugin.Instance?.RemoveListener(_updateCameraListener);
                _updateCameraListener = null;
            }

            if (Player != null && Player.IsValid)
            {
                var pawn = Player.PlayerPawn?.Value;
                if (pawn != null && pawn.IsValid && pawn.CameraServices != null)
                {
                    pawn.CameraServices.ViewEntity.Raw = uint.MaxValue;
                    Utilities.SetStateChanged(pawn, "CBasePlayerPawn", "m_pCameraServices");
                }
            }

            _cameraProp?.RemoveIfValid(Player);
            _cameraProp = null;
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            Shapeshift();
        }

        private void Shapeshift()
        {
            //Check if reshapeshifting
            if (_isShapeshifted)
            {
                if (_playerShapeshiftProp != null && _playerShapeshiftProp.IsValid)
                {
                    var model = Props[RandomProvider.Next(Props.Count)];
                    _playerShapeshiftProp.SetModelTracked(model, Player);
                    StartCooldown(3);
                }
                return;
            }

            var pawn = Player?.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid || pawn.CameraServices == null) return;

            BreakTransformation();
            if (!WeaponStrip())
                return;

            pawn.SetColor(Color.FromArgb(0, 255, 255, 255));

            _cameraProp = Warcraft.CreateEntityByNameSafe<CDynamicProp>("prop_dynamic");
            if (_cameraProp == null)
            {
                WeaponRestore();
                SetDefaultAppearance();
                return;
            }
            _cameraProp.Teleport(Player.CalculatePositionInFront(-110, 90), pawn.V_angle, Vector.Zero);
            _cameraProp.DispatchSpawnWithModel("models/tools/bullet_hit_marker.vmdl", Player);
            _cameraProp.SetColor(Color.FromArgb(0, 255, 255, 255));

            _playerShapeshiftProp = Warcraft.CreateEntityByNameSafe<CDynamicProp>("prop_dynamic_override");
            if (_playerShapeshiftProp == null)
            {
                _cameraProp.RemoveIfValid();
                _cameraProp = null;
                WeaponRestore();
                SetDefaultAppearance();
                return;
            }

            _playerShapeshiftProp.Collision.CollisionGroup = (byte)CollisionGroup.COLLISION_GROUP_NEVER;
            _playerShapeshiftProp.Collision.SolidFlags = 12;
            _playerShapeshiftProp.Collision.SolidType = SolidType_t.SOLID_VPHYSICS;
            _playerShapeshiftProp.Spawnflags = 256U;

            var shapeshiftModel = Props[RandomProvider.Next(Props.Count)];
            _playerShapeshiftProp.Teleport(pawn.AbsOrigin, pawn.AbsRotation, Vector.Zero);
            _playerShapeshiftProp.DispatchSpawnWithModel(shapeshiftModel, Player);
            Warcraft.SafeSetStateChanged(_playerShapeshiftProp, "CBaseModelEntity", "m_Collision");
            _playerShapeshiftProp.SetParent(pawn);

            pawn.CameraServices.ViewEntity.Raw = _cameraProp.EntityHandle.Raw;
            Utilities.SetStateChanged(pawn, "CBasePlayerPawn", "m_pCameraServices");
            Player.EmitSound("Player.SnowballEquip", volume: 0.5f);

            _updateCameraListener = new OnTick(UpdateCamera);
            WarcraftPlugin.Instance.RegisterListener(_updateCameraListener);

            _isShapeshifted = true;
            StartCooldown(3);
        }

        private void UpdateCamera()
        {
            if (Player == null || !Player.IsValid || !Player.IsAlive())
            {
                UnhookCamera();
                return;
            }

            if (_cameraProp == null || !_cameraProp.IsValid)
            {
                if (_isShapeshifted)
                    UnShapeshift();
                else
                    UnhookCamera();
                return;
            }

            var pawn = Player.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid || pawn.MovementServices == null)
            {
                BreakTransformation();
                return;
            }

            //Unhook if attack button is pressed
            if ((pawn.MovementServices.Buttons.ButtonStates[0] & (ulong)PlayerButtons.Attack) != 0)
            {
                BreakTransformation();
                return;
            }

            var eyePos = pawn.EyePosition();
            var desiredPos = Player.CalculatePositionInFront(-110, 90);
            var trace = RayTracer.TraceLine(eyePos, desiredPos, ignoreEntity: pawn);
            var finalPos = desiredPos;
            if (trace.State == RayTracer.TraceState.Hit && trace.End != null)
            {
                var dx = trace.End.X - eyePos.X;
                var dy = trace.End.Y - eyePos.Y;
                var dz = trace.End.Z - eyePos.Z;
                var dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (dist > 8f)
                {
                    var scale = (dist - 8f) / dist;
                    finalPos = new Vector(eyePos.X + dx * scale, eyePos.Y + dy * scale, eyePos.Z + dz * scale);
                }
                else
                {
                    finalPos = eyePos;
                }
            }

            _cameraProp.Teleport(finalPos, pawn.V_angle, Vector.Zero);
        }

        private bool WeaponStrip()
        {
            _weaponList.Clear();
            _hadKnifeBeforeShift = false;
            var pawn = Player.PlayerPawn?.Value;
            if (pawn == null || pawn.WeaponServices == null) return false;

            pawn.WeaponServices.PreventWeaponPickup = true;

            try
            {
                Player.DropWeaponByDesignerName("weapon_c4");

                foreach (var weapon in pawn.WeaponServices.MyWeapons)
                {
                    var heldWeapon = weapon?.Value;
                    if (heldWeapon == null || !heldWeapon.IsValid)
                        continue;

                    var normalized = WeaponTypes.NormalizeName(heldWeapon.DesignerName);
                    if (normalized.StartsWith("knife", StringComparison.Ordinal))
                    {
                        _hadKnifeBeforeShift = true;
                        continue;
                    }

                    if (normalized == "c4")
                        continue;

                    if (ShouldPreserveWeapon(heldWeapon.DesignerName) ||
                        normalized is "taser" or "decoy" or "flashbang" or "hegrenade" or "smokegrenade" or "molotov" or "incgrenade")
                    {
                        var ccsWeapon = heldWeapon.As<CCSWeaponBase>();
                        var canonicalName = !string.IsNullOrWhiteSpace(ccsWeapon?.VData?.Name)
                            ? ccsWeapon.VData.Name
                            : heldWeapon.DesignerName;
                        var reserve = heldWeapon.ReserveAmmo.Length > 0
                            ? heldWeapon.ReserveAmmo[0]
                            : -1;
                        _weaponList.Add(new SavedWeaponState(canonicalName, heldWeapon.Clip1, reserve));
                    }
                }

                Player.RemoveWeapons();
                return true;
            }
            catch (Exception)
            {
                pawn.WeaponServices.PreventWeaponPickup = false;
                _weaponList.Clear();
                using var debug = DebugTrace.Begin(Player, this);
                debug.Log(DebugCategory.Gameplay, "shapeshifter.weapon_strip", "failed", "weapon_operation_exception");
                return false;
            }
        }

        private void WeaponRestore()
        {
            var pawn = Player?.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid || pawn.WeaponServices == null) return;

            pawn.WeaponServices.PreventWeaponPickup = false;
            if (Player.IsAlive())
            {
                if (_hadKnifeBeforeShift && Player.GetWeaponBySlot(gear_slot_t.GEAR_SLOT_KNIFE) == null)
                {
                    var knifeName = Player.Team == CsTeam.Terrorist ? "weapon_knife_t" : "weapon_knife";
                    Player.GiveWeapon(knifeName);
                }

                foreach (var saved in _weaponList)
                {
                    var restored = Player.GiveWeapon(saved.WeaponName);
                    if (restored != null && restored.IsValid)
                    {
                        if (saved.Clip1 >= 0)
                        {
                            restored.Clip1 = saved.Clip1;
                            Warcraft.SafeSetStateChanged(restored, "CBasePlayerWeapon", "m_iClip1");
                        }

                        if (saved.ReserveAmmo >= 0 && restored.ReserveAmmo.Length > 0)
                        {
                            restored.ReserveAmmo[0] = saved.ReserveAmmo;
                            Warcraft.SafeSetStateChanged(restored, "CBasePlayerWeapon", "m_pReserveAmmo");
                        }
                    }
                }
            }

            _weaponList.Clear();
            _hadKnifeBeforeShift = false;
        }

        internal static bool ShouldPreserveWeapon(string designerName)
        {
            var weaponName = WeaponTypes.NormalizeName(designerName);
            return !string.IsNullOrWhiteSpace(weaponName) &&
                   !weaponName.StartsWith("knife", StringComparison.Ordinal) &&
                   weaponName != "c4" &&
                   weaponName != "taser" &&
                   weaponName != "decoy" &&
                   weaponName != "flashbang" &&
                   weaponName != "hegrenade" &&
                   weaponName != "smokegrenade" &&
                   weaponName != "molotov" &&
                   weaponName != "incgrenade" &&
                   weaponName != "tagrenade" &&
                   weaponName != "breachcharge";
        }

        private static readonly List<string> Props =
        [
            "models/props/de_dust/dust_aid_crate_56.vmdl",
            "models/props/de_dust/dust_food_crates_56.vmdl",
            "models/props/de_dust/dust_rusty_barrel.vmdl",
            "models/props/de_dust/grainbasket01a.vmdl",
            "models/props/de_dust/grainbasket01c.vmdl",
            "models/props/de_dust/pallet02.vmdl",
            "models/props/de_dust/stoneblocks48.vmdl",
            "models/props/de_dust/wagon.vmdl",
            "models/props/de_inferno/claypot02.vmdl",
            "models/props/de_inferno/cinderblock.vmdl",
            "models/props/de_inferno/wire_spool01_new.vmdl",
            "models/props/hr_vertigo/vertigo_tools/toolbox_small.vmdl",
            "models/props/hr_vertigo/warning_barrel/warning_barrel.vmdl",
            "models/props/de_mirage/pillow_a.vmdl",
            "models/props/hr_massive/survival_carpets/survival_carpet_01.vmdl",
            "models/props/de_aztec/hr_aztec/aztec_stairs/aztec_stairs_01_loose_rock_03.vmdl",
            "models/props/cs_italy/bananna.vmdl",
            "models/props/de_nuke/crate_extrasmall.vmdl",
            "models/props/de_nuke/hr_nuke/nuke_cars/nuke_compact01.vmdl",
            "models/de_overpass/junk/cardboard_box/cardboard_box_4.vmdl",
            "models/de_overpass/overpass_cardboard_box/overpass_cardboard_box_01.vmdl",
            "models/de_inferno/wood_fruit_container/wood_fruit_container_01.vmdl",
            "models/props/de_aztec/hr_aztec/aztec_pottery/aztec_pottery_vase_03.vmdl",
            "models/props/de_aztec/hr_aztec/aztec_pottery/aztec_pottery_cup_01.vmdl",
            "models/props/de_dust/hr_dust/dust_pottery/dust_pottery_01.vmdl",
            "models/props/cs_office/computer_caseb.vmdl",
            "models/props/cs_office/file_box.vmdl",
            "models/props/cs_office/ladder_office.vmdl",
            "models/props/cs_office/plant01.vmdl",
            "models/props/cs_office/radio.vmdl",
            "models/props/cs_office/snowman_face.vmdl",
            "models/props/cs_office/sofa.vmdl",
            "models/props/cs_office/trash_can.vmdl",
            "models/props/cs_office/vending_machine.vmdl"
        ];
    }

    internal class ImposterSyndromEffect(CCSPlayerController owner, float onTickInterval) : WarcraftEffect(owner, onTickInterval: onTickInterval)
    {
        float _startingTickInterval;
        public override void OnStart() { _startingTickInterval = OnTickInterval; }
        public override void OnTick()
        {
            if (Owner == null || !Owner.IsValid || !Owner.IsAlive()) return;
            var pawn = Owner.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid || pawn.EntitySpottedState == null) return;

            if (pawn.EntitySpottedState.Spotted)
            {
                var wcPlayer = Owner?.GetWarcraftPlayer();
                if (wcPlayer == null) return;

                //chance to notify
                if (Warcraft.RollAbilityCheck(wcPlayer.GetAbilityLevel(2)))
                {
                    Owner.PrintToCenter(Localizer["shapeshifter.spotted"]);
                    Owner.EmitSound("UI.PlayerPingUrgent", volume: 0.2f);
                    Owner.AdrenalineSurgeEffect(0.2f);
                    OnTickInterval = 5; //Add delay before next check
                }
            }
            else
            {
                //Reset tick interval when no longer spotted
                OnTickInterval = _startingTickInterval;
            }
        }
        public override void OnFinish() { }
    }

    internal class CloneDecoyEffect(CCSPlayerController owner, float duration, Vector decoyVector) : WarcraftEffect(owner, duration, destroyOnDeath: false)
    {
        private readonly Vector _decoyVector = decoyVector;
        private CPhysicsPropMultiplayer _clone;
        private CPhysicsPropMultiplayer _cloneDebrisHead;

        public override void OnStart()
        {
            if (Owner?.IsValid != true)
            {
                Destroy();
                return;
            }

            var ownerPawn = Owner.PlayerPawn?.Value;
            if (ownerPawn == null || !ownerPawn.IsValid)
            {
                Destroy();
                return;
            }

            const string bustModel = "models/generic/bust_02/bust_02_a.vmdl";
            _clone = Warcraft.CreateEntityByNameSafe<CPhysicsPropMultiplayer>("prop_physics_multiplayer");
            if (_clone == null) { Destroy(); return; }

            using var debug = DebugTrace.Begin(Owner);
            _clone.Teleport(_decoyVector.Clone().Add(z: -2), new QAngle(0, ownerPawn.GetEyeAngles().Y, 0), Vector.Zero);
            _clone.DispatchSpawnWithModel(bustModel, Owner);

            var operation = DebugTrace.Current;
            WarcraftPlugin.Instance.AddTimer(0.05f, () =>
            {
                using var resumed = DebugTrace.Resume(operation);
                if (_clone == null || !_clone.IsValid || Owner?.IsValid != true || !Owner.PawnIsAlive) return;
                var cloneModel = Owner.PlayerPawn?.Value?.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState?.ModelName;
                if (string.IsNullOrEmpty(cloneModel))
                {
                    using var failed = DebugTrace.Begin(Owner);
                    failed.Log(DebugCategory.Models, "shapeshifter.clone", "rejected", "missing_model");
                    return;
                }
                _clone.SetModelTracked(cloneModel, Owner);
            }, CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);

            _cloneDebrisHead = Warcraft.CreateEntityByNameSafe<CPhysicsPropMultiplayer>("prop_physics_multiplayer");
            if (_cloneDebrisHead == null) { Destroy(); return; }

            _cloneDebrisHead.Teleport(_decoyVector.Clone().Add(z: 35), new QAngle(), Vector.Zero);
            _cloneDebrisHead.DispatchSpawnWithModel(bustModel, Owner);
            _cloneDebrisHead.SetColor(Color.FromArgb(1, 255, 255, 255));
        }

        public override void OnTick()
        {
            if (_clone != null && !_clone.IsValid && _cloneDebrisHead?.IsValid == true)
            {
                _cloneDebrisHead.AcceptInput("Break");
                Destroy();
                return;
            }

            if (_cloneDebrisHead == null || !_cloneDebrisHead.IsValid)
            {
                _clone?.RemoveIfValid();
                Destroy();
            }
        }

        public override void OnFinish()
        {
            _clone?.RemoveIfValid();

            if (_cloneDebrisHead?.IsValid == true)
            {
                _cloneDebrisHead?.AcceptInput("Break");
            }
        }
    }
}
