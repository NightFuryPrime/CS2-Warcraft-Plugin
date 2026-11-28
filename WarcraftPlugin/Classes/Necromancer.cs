using System;
using System.Drawing;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Helpers;
using CounterStrikeSharp.API;
using System.Collections.Generic;
using System.Linq;
using g3;
using WarcraftPlugin.Models;
using WarcraftPlugin.Core;
using WarcraftPlugin.Core.Effects;
using CounterStrikeSharp.API.Modules.Timers;
using WarcraftPlugin.Summons;
using WarcraftPlugin.Events.ExtendedEvents;

namespace WarcraftPlugin.Classes
{
    internal class Necromancer : WarcraftClass
    {
        public override string DisplayName => "Necromancer";
        public override Color DefaultColor => Color.Black;

        public override List<string> PreloadResources =>
        [
            "models/chicken/chicken.vmdl"
        ];

        private readonly List<IWarcraftAbility> _abilities =
        [
            new WarcraftAbility("Life Drain", "Heal for 6/12/18/24/30% of damage dealt."),
            new WarcraftAbility("Poison Cloud", "Smoke cloud deals 2/4/6/8/10 damage per tick."),
            new WarcraftAbility("Splintered Soul", "16/32/48/64/80% chance to cheat death."),
            new WarcraftCooldownAbility("Raise Dead", "Summon a horde of undead chicken to fight for you.", 50f)
        ];

        public override List<IWarcraftAbility> Abilities => _abilities;

        private readonly List<Zombie> _zombies = new();
        private static readonly HashSet<Necromancer> _activeInstances = new();
        private const int _maxZombies = 10;
        private bool _hasCheatedDeath = false;
        private Timer _zombieUpdateTimer;
        private Timer _cheatDeathTimer;
        private const string PoisonGrenadeName = "Poison cloud";

        public override void Register()
        {
            _activeInstances.Add(this);
            RegisterHooks()
                .Hook<EventPlayerSpawn>(PlayerSpawn)
                .Hook<EventRoundEnd>(RoundEnd)
                .Hook<EventRoundStart>(RoundStart)
                .Hook<EventPlayerDeath>(PlayerDeath)
                .Hook<EventPlayerHurtOther>(PlayerHurtOther)
                .Hook<EventGrenadeThrown>(GrenadeThrown)
                .Hook<EventSmokegrenadeDetonate>(SmokegrenadeDetonate)
                .Hook<EventSpottedEnemy>(SpottedPlayer)
                .Hook<EventItemEquip>(ItemEquip);

            RegisterAbilities()
                .Bind(3, Ultimate);
        }

        internal static void CleanupAllZombies()
        {
            foreach (var instance in _activeInstances.ToArray())
            {
                instance.CancelCheatDeathTimer();
                instance.KillZombies();
            }
            _activeInstances.Clear();
        }

        public override void OnPlayerSpawned()
        {
            ResetPlayerPoisonSmokes();
            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                Server.NextFrame(() =>
                {
                    if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                    if (Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;
                    if (!TryGetAlivePawn(out var spawnPawn)) return;

                    var myWeapons = spawnPawn.WeaponServices?.MyWeapons;
                    if (myWeapons != null)
                    {
                        foreach (var handle in myWeapons)
                        {
                            if (handle?.Value is { IsValid: true, DesignerName: "weapon_smokegrenade" })
                                return;
                        }
                    }

                    var smoke = Player.GiveWeapon<CBasePlayerWeapon>("weapon_smokegrenade");
                    if (smoke?.AttributeManager?.Item != null)
                    {
                        smoke.AttributeManager.Item.CustomName = PoisonGrenadeName;
                    }
                });
            }
        }

        public override void OnPlayerDisconnected()
        {
            _activeInstances.Remove(this);
            CancelCheatDeathTimer();
            KillZombies();
        }

        public override void PlayerChangingToAnotherRace()
        {
            _activeInstances.Remove(this);
            CancelCheatDeathTimer();
            KillZombies();
            ResetPlayerPoisonSmokes();
            base.PlayerChangingToAnotherRace();
        }

        private void CancelCheatDeathTimer()
        {
            _cheatDeathTimer?.Kill();
            _cheatDeathTimer = null;
        }

        private void PlayerSpawn(EventPlayerSpawn spawn) => OnPlayerSpawned();

        private void PlayerDeath(EventPlayerDeath death)
        {
            KillZombies();
            ResetPlayerPoisonSmokes();
            var splinterLevel = WarcraftPlayer.GetAbilityLevel(2);
            if (splinterLevel <= 0 || Player == null || !Player.IsValid) return;

            var pawn = Player.PlayerPawn?.Value;
            if (pawn != null && pawn.IsValid && !_hasCheatedDeath && pawn.Health <= 0)
            {
                if (Warcraft.RollAbilityCheck(splinterLevel, 80))
                {
                    _hasCheatedDeath = true;
                    CancelCheatDeathTimer();
                    _cheatDeathTimer = WarcraftPlugin.Instance.AddTimer(2f, () =>
                    {
                        _cheatDeathTimer = null;
                        if (Player == null || !Player.IsValid || Player.IsAlive()) return;
                        if (Player.GetWarcraftPlayer()?.GetClass() != this) return;
                        if (Player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist)) return;

                        Player.PrintToChat(" " + Localizer["necromancer.cheatdeath"]);
                        Player.Respawn();

                        Server.NextFrame(() =>
                        {
                            if (Player?.IsValid == true && Player.IsAlive() && Player.GetWarcraftPlayer()?.GetClass() == this)
                            {
                                Player.SetHp(1);
                                var respawnPawn = Player.PlayerPawn?.Value;
                                if (respawnPawn != null && respawnPawn.IsValid)
                                {
                                    Warcraft.SpawnParticle(respawnPawn.AbsOrigin, "particles/explosions_fx/explosion_smokegrenade_init.vpcf", 2);
                                }
                                Player.EmitSound("Player.BecomeGhost", volume: 0.5f);
                            }
                        });
                    }, TimerFlags.STOP_ON_MAPCHANGE);
                }
            }
        }

        private void SmokegrenadeDetonate(EventSmokegrenadeDetonate detonate)
        {
            if (detonate.Userid == null || Player == null || !Player.IsValid || detonate.Userid.Handle != Player.Handle)
                return;

            if (WarcraftPlayer.GetAbilityLevel(1) > 0)
            {
                new PoisonCloudEffect(Player, 13, new Vector(detonate.X, detonate.Y, detonate.Z)).Start();
            }
        }

        private void GrenadeThrown(EventGrenadeThrown thrown)
        {
            var poisonLevel = WarcraftPlayer.GetAbilityLevel(1);
            if (poisonLevel > 0 && thrown.Weapon == "smokegrenade")
            {
                var ownerPawn = Player?.PlayerPawn;
                if (ownerPawn == null || !ownerPawn.IsValid)
                    return;

                var smokeGrenade = Utilities.FindAllEntitiesByDesignerName<CSmokeGrenadeProjectile>("smokegrenade_projectile")
                    .Where(x => x != null && x.IsValid && x.Thrower != null && x.Thrower.Index == ownerPawn.Index)
                    .OrderByDescending(x => x.CreateTime)
                    .FirstOrDefault();

                if (smokeGrenade == null) return;

                var red = Math.Clamp(100 - (int)((float)poisonLevel * (100f / 5f)), 0, 255);
                var smokeColor = Color.FromArgb(red, 255, 0); //slight red shift
                smokeGrenade.SmokeColor.X = smokeColor.R;
                smokeGrenade.SmokeColor.Y = smokeColor.G;
                smokeGrenade.SmokeColor.Z = smokeColor.B;
                Warcraft.SafeSetStateChanged(smokeGrenade, "CSmokeGrenadeProjectile", "m_vSmokeColor");
            }
        }

        private void PlayerHurtOther(EventPlayerHurtOther hurt)
        {
            if (Warcraft.SuppressesWeaponOnHitProcs) return;
            var drainLevel = WarcraftPlayer.GetAbilityLevel(0);
            if (drainLevel <= 0 || hurt.DmgHealth <= 0) return;

            var attacker = hurt.Attacker;
            var victim = hurt.Userid;
            if (attacker == null || attacker.UserId != Player.UserId || victim == null || !victim.IsAlive() || victim.AllyOf(Player) || victim.Handle == Player.Handle) return;

            var attackerPawn = attacker.PlayerPawn?.Value;
            if (attackerPawn != null && attackerPawn.IsValid && attackerPawn.Health < attackerPawn.MaxHealth)
            {
                var healthDrained = (int)(hurt.DmgHealth * ((float)drainLevel / WarcraftPlugin.MaxSkillLevel * 0.3f));
                if (healthDrained <= 0)
                    return;

                var healAmount = Player.Heal(healthDrained, GetAbility(0).DisplayName);
                if (healAmount <= 0)
                    return;

                var victimPawn = victim.PlayerPawn?.Value;
                if (victimPawn != null && victimPawn.IsValid)
                {
                    Warcraft.SpawnParticle(victimPawn.AbsOrigin.Clone().Add(z: 30), "particles/critters/chicken/chicken_impact_burst_zombie.vpcf");
                }
                victim.PrintToChat($" {Localizer["necromancer.lifedrain", Player.GetRealPlayerName(), healAmount]}");
            }
        }

        private void RoundStart(EventRoundStart start)
        {
            CancelCheatDeathTimer();
            KillZombies();
            _hasCheatedDeath = false;
        }

        private void RoundEnd(EventRoundEnd end)
        {
            CancelCheatDeathTimer();
            KillZombies();
            ResetPlayerPoisonSmokes();
        }

        private void KillZombies()
        {
            _zombieUpdateTimer?.Kill();
            _zombieUpdateTimer = null;

            for (int i = _zombies.Count - 1; i >= 0; i--)
            {
                _zombies[i]?.Kill();
            }

            _zombies.Clear();
        }

        private void Ultimate()
        {
            if (WarcraftPlayer.GetAbilityLevel(3) < 1 || !IsAbilityReady(3)) return;

            RaiseDead();
            StartCooldown(3);
        }

        private void RaiseDead()
        {
            KillZombies();

            Player.EmitSound("Player.BecomeGhost", volume: 0.5f);

            for (int i = 0; i < _maxZombies; i++)
            {
                var zombie = new Zombie(Player);
                if (zombie.IsValid)
                    _zombies.Add(zombie);
            }

            _zombieUpdateTimer?.Kill();

            _zombieUpdateTimer = WarcraftPlugin.Instance.AddTimer(0.1f, () =>
            {
                var hasValidZombies = false;
                var zombieCount = Math.Max(1, _zombies.Count);
                for (int i = _zombies.Count - 1; i >= 0; i--)
                {
                    if (i >= _zombies.Count)
                        continue;

                    var zombie = _zombies[i];
                    if (zombie != null && zombie.IsValid)
                    {
                        zombie.FavouritePosition = ((i + 1) * 100) / zombieCount;
                        zombie.Update();
                        if (zombie.IsValid)
                            hasValidZombies = true;
                    }
                }

                if (!hasValidZombies)
                {
                    _zombieUpdateTimer?.Kill();
                    _zombieUpdateTimer = null;
                    _zombies.Clear();
                }
            }, TimerFlags.REPEAT | TimerFlags.STOP_ON_MAPCHANGE);
        }

        private void SpottedPlayer(EventSpottedEnemy enemy)
        {
            if (Player == null || !Player.IsValid || enemy.UserId == null || !enemy.UserId.IsAlive() || enemy.UserId.AllyOf(Player) || enemy.UserId.Handle == Player.Handle)
                return;

            for (int i = _zombies.Count - 1; i >= 0; i--)
            {
                var zombie = _zombies[i];
                if (zombie != null && zombie.IsValid)
                    zombie.SetEnemy(enemy.UserId);
            }
        }

        private void ItemEquip(EventItemEquip equip)
        {
            if (Player == null || !Player.IsValid || equip.Userid?.Handle != Player.Handle) return;
            if (WarcraftPlayer.GetAbilityLevel(1) <= 0) return;

            var activeWeapon = Player.PlayerPawn?.Value?.WeaponServices?.ActiveWeapon?.Value;
            if (activeWeapon?.DesignerName == "weapon_smokegrenade" && activeWeapon.AttributeManager?.Item != null)
            {
                activeWeapon.AttributeManager.Item.CustomName = PoisonGrenadeName;
            }
        }

        private void ResetPlayerPoisonSmokes()
        {
            if (Player == null || !Player.IsValid) return;
            var myWeapons = Player.PlayerPawn?.Value?.WeaponServices?.MyWeapons;
            if (myWeapons == null)
                return;

            foreach (var handle in myWeapons)
            {
                var weapon = handle?.Value;
                if (weapon != null && weapon.IsValid && weapon.AttributeManager?.Item?.CustomName == PoisonGrenadeName)
                {
                    weapon.AttributeManager.Item.CustomName = string.Empty;
                }
            }
        }

        internal class PoisonCloudEffect : WarcraftEffect
        {
            readonly int _cloudHeight = 100;
            readonly int _cloudWidth = 260;
            private Box3d _hurtBox;
            private readonly Vector _cloudPos;
            private readonly int _damagePerTick;
            private readonly int _ownerTeam;

            public PoisonCloudEffect(CCSPlayerController owner, float duration, Vector cloudPos)
                : base(owner, duration, destroyOnDeath: false, destroyOnSpawn: false)
            {
                _cloudPos = cloudPos;
                _damagePerTick = Math.Max(0, owner.GetWarcraftPlayer()?.GetAbilityLevel(1) * 2 ?? 0);
                _ownerTeam = owner?.PlayerPawn?.Value?.TeamNum ?? (int)(owner?.Team ?? CsTeam.None);
            }

            public override void OnStart()
            {
                var hurtBoxPoint = _cloudPos.With(z: _cloudPos.Z + _cloudHeight / 2);
                _hurtBox = Warcraft.CreateBoxAroundPoint(hurtBoxPoint, _cloudWidth, _cloudWidth, _cloudHeight);
            }

            public override void OnTick()
            {
                if (_damagePerTick <= 0 || Owner?.IsValid != true)
                    return;

                foreach (var player in PlayerCache.GetPlayers())
                {
                    if (player == null || !player.IsAlive()) continue;
                    var pawn = player.PlayerPawn?.Value;
                    if (pawn == null || !pawn.IsValid || pawn.TeamNum == _ownerTeam || pawn.AbsOrigin == null) continue;
                    var origin = pawn.AbsOrigin;
                    if (!_hurtBox.Contains(new Vector3d(origin.X, origin.Y, origin.Z + 20))) continue;
                    player.TakeDamage(_damagePerTick, Owner, KillFeedIcon.prop_exploding_barrel, damageKind: DamageKind.DamageOverTime);
                }
            }

            public override void OnFinish() { }
        }
    }
}
