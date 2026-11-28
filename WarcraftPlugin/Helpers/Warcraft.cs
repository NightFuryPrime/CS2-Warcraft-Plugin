using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API;
using System.Drawing;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Globalization;
using Vector = CounterStrikeSharp.API.Modules.Utils.Vector;
using CounterStrikeSharp.API.Modules.Memory;
using System.Runtime.InteropServices;
using System.Linq;
using g3;
using System.Collections.Generic;
using WarcraftPlugin.Models;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Timers;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Linq.Expressions;
using Stopwatch = System.Diagnostics.Stopwatch;
using WarcraftPlugin.Diagnostics;

namespace WarcraftPlugin.Helpers
{
    public enum DamageKind
    {
        Weapon = 0,
        AbilityDirect = 1,
        DamageOverTime = 2,
        Reflected = 3,
        Cleave = 4
    }

    /// <summary>
    /// The Warcraft class provides various utility methods for interacting with the game environment,
    /// including drawing laser beams, spawning particles and explosions, manipulating player attributes,
    /// and performing geometric calculations.
    /// </summary>
    public static partial class Warcraft
    {
        private readonly record struct PendingScriptedHurt(
            long Token,
            nint AttackerHandle,
            nint VictimHandle,
            float TickTime,
            DamageKind Kind);

        internal readonly struct ScriptedHurtDispatchScope : IDisposable
        {
            private readonly DamageKind? _previous;
            private readonly bool _active;

            internal ScriptedHurtDispatchScope(DamageKind? previous, DamageKind current)
            {
                _previous = previous;
                _active = true;
                _activeDispatchDamageKind = current;
            }

            public void Dispose()
            {
                if (_active)
                {
                    _activeDispatchDamageKind = _previous;
                }
            }
        }

        [ThreadStatic]
        private static DamageKind? _activeScriptedDamageKind;
        [ThreadStatic]
        private static DamageKind? _activeDispatchDamageKind;
        [ThreadStatic]
        private static bool _scriptedDamageBlockedByPreHook;
        [ThreadStatic]
        private static List<PendingScriptedHurt> _pendingScriptedHurts;
        [ThreadStatic]
        private static long _nextScriptedHurtToken;
        private static int _cachedTakeDamageInfoSize;

        internal static DamageKind? ActiveScriptedDamageKind => _activeScriptedDamageKind ?? _activeDispatchDamageKind;
        internal static bool SuppressesWeaponOnHitProcs =>
            ActiveScriptedDamageKind is DamageKind.DamageOverTime or DamageKind.Reflected or DamageKind.Cleave;
        internal static void MarkScriptedDamageBlocked() => _scriptedDamageBlockedByPreHook = true;

        internal static long EnqueuePendingScriptedHurt(nint attackerHandle, nint victimHandle, float tickTime, DamageKind kind)
        {
            var queue = _pendingScriptedHurts ??= new List<PendingScriptedHurt>(4);
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                if (MathF.Abs(queue[i].TickTime - tickTime) > 0.10f)
                {
                    queue.RemoveAt(i);
                }
            }

            var token = ++_nextScriptedHurtToken;
            queue.Add(new PendingScriptedHurt(token, attackerHandle, victimHandle, tickTime, kind));
            return token;
        }

        internal static void CancelPendingScriptedHurt(long token)
        {
            var queue = _pendingScriptedHurts;
            if (queue == null || queue.Count == 0)
                return;

            for (int i = queue.Count - 1; i >= 0; i--)
            {
                if (queue[i].Token == token)
                {
                    queue.RemoveAt(i);
                    return;
                }
            }
        }

        internal static ScriptedHurtDispatchScope TryBeginScriptedHurtDispatch(nint attackerHandle, nint victimHandle, float tickTime)
        {
            var queue = _pendingScriptedHurts;
            if (queue != null && queue.Count > 0)
            {
                for (int i = queue.Count - 1; i >= 0; i--)
                {
                    if (MathF.Abs(queue[i].TickTime - tickTime) > 0.10f)
                    {
                        queue.RemoveAt(i);
                    }
                }
            }

            if (_activeScriptedDamageKind.HasValue)
            {
                if (queue != null)
                {
                    for (int i = 0; i < queue.Count; i++)
                    {
                        if (queue[i].VictimHandle == victimHandle &&
                            (queue[i].AttackerHandle == attackerHandle || attackerHandle == nint.Zero))
                        {
                            queue.RemoveAt(i);
                            break;
                        }
                    }
                }

                return new ScriptedHurtDispatchScope(_activeDispatchDamageKind, _activeScriptedDamageKind.Value);
            }

            if (queue != null)
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    if (queue[i].VictimHandle == victimHandle &&
                        (queue[i].AttackerHandle == attackerHandle || attackerHandle == nint.Zero))
                    {
                        var kind = queue[i].Kind;
                        queue.RemoveAt(i);
                        return new ScriptedHurtDispatchScope(_activeDispatchDamageKind, kind);
                    }
                }
            }

            return default;
        }

        private static readonly Lazy<Func<CCSPlayerPawn, QAngle>> EyeAnglesResolver = new(ResolveEyeAnglesGetter);
        private static readonly Lazy<Action<CBasePlayerPawn, CTakeDamageInfo>> TakeDamageInvoker = new(ResolveTakeDamageInvoker);

        private static Action<CBasePlayerPawn, CTakeDamageInfo> ResolveTakeDamageInvoker()
        {
            try
            {
                var vfType = typeof(VirtualFunctions);
                string[] candidates =
                [
                    "CBaseEntity_TakeDamageOld",
                    "CBaseEntity_TakeDamage",
                ];

                foreach (var baseName in candidates)
                {
                    var directField = vfType.GetField(baseName, BindingFlags.Public | BindingFlags.Static);
                    if (directField?.GetValue(null) is Delegate directDelegate)
                    {
                        var method = directDelegate.Method;
                        var target = directDelegate.Target;
                        return BuildTakeDamageInvoker(target, method);
                    }

                    var funcField = vfType.GetField($"{baseName}Func", BindingFlags.Public | BindingFlags.Static);
                    var funcValue = funcField?.GetValue(null);
                    if (funcValue != null)
                    {
                        var invoke = funcValue.GetType().GetMethod("Invoke", BindingFlags.Public | BindingFlags.Instance);
                        if (invoke != null)
                        {
                            return BuildTakeDamageInvoker(funcValue, invoke);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                PersistentLogger.Warn(nameof(Warcraft), $"Failed to resolve TakeDamage virtual function ({ex.Message}); falling back to direct health adjustment.");
                return (_, _) => { };
            }

            Console.WriteLine("[Warcraft] Warning: unable to resolve TakeDamage virtual function; scripted damage effects disabled.");
            PersistentLogger.Warn(nameof(Warcraft), "Unable to resolve TakeDamage virtual function; scripted damage effects disabled.");
            return (_, _) => { };
        }

        private static Action<CBasePlayerPawn, CTakeDamageInfo> BuildTakeDamageInvoker(object target, MethodInfo method)
        {
            if (method == null)
                return (_, _) => { };

            var parameters = method.GetParameters();

            try
            {
                var pawnParam = Expression.Parameter(typeof(CBasePlayerPawn), "pawn");
                var infoParam = Expression.Parameter(typeof(CTakeDamageInfo), "info");
                var callArgs = new Expression[parameters.Length];

                for (int i = 0; i < parameters.Length; i++)
                {
                    var paramType = parameters[i].ParameterType;
                    if (paramType.IsByRef)
                        throw new NotSupportedException("ByRef parameter requires fallback invoker.");

                    if (paramType.IsAssignableFrom(typeof(CBasePlayerPawn)) ||
                        typeof(CBaseEntity).IsAssignableFrom(paramType) ||
                        typeof(CEntityInstance).IsAssignableFrom(paramType))
                    {
                        callArgs[i] = Expression.Convert(pawnParam, paramType);
                    }
                    else if (paramType.IsAssignableFrom(typeof(CTakeDamageInfo)))
                    {
                        callArgs[i] = Expression.Convert(infoParam, paramType);
                    }
                    else
                    {
                        callArgs[i] = Expression.Default(paramType);
                    }
                }

                var instanceExpr = method.IsStatic ? null : Expression.Constant(target);
                var callExpr = Expression.Call(instanceExpr, method, callArgs);
                var compiled = Expression.Lambda<Action<CBasePlayerPawn, CTakeDamageInfo>>(callExpr, pawnParam, infoParam).Compile();
                return (pawn, info) =>
                {
                    if (pawn == null || info == null)
                        return;
                    compiled(pawn, info);
                };
            }
            catch
            {
                return (pawn, info) =>
                {
                    if (pawn == null)
                        return;

                    var args = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        var paramType = parameters[i].ParameterType;

                        if (paramType.IsInstanceOfType(pawn) ||
                            typeof(CBaseEntity).IsAssignableFrom(paramType) ||
                            typeof(CEntityInstance).IsAssignableFrom(paramType))
                        {
                            args[i] = pawn;
                        }
                        else if (info != null && (paramType.IsInstanceOfType(info) || paramType.IsAssignableFrom(typeof(CTakeDamageInfo))))
                        {
                            args[i] = info;
                        }
                        else
                        {
                            args[i] = paramType.IsValueType ? Activator.CreateInstance(paramType) : null;
                        }
                    }

                    method.Invoke(target, args);
                };
            }
        }

        private static Func<CCSPlayerPawn, QAngle> ResolveEyeAnglesGetter()
        {
            QAngle DefaultAngle(CCSPlayerPawn pawn) => pawn?.AbsRotation ?? new QAngle();

            try
            {
                var pawnType = typeof(CCSPlayerPawnBase);

                var eyeAnglesProp = pawnType.GetProperty("EyeAngles", BindingFlags.Public | BindingFlags.Instance);
                if (eyeAnglesProp?.GetMethod != null && typeof(QAngle).IsAssignableFrom(eyeAnglesProp.PropertyType))
                {
                    var getter = (Func<CCSPlayerPawnBase, QAngle>)Delegate.CreateDelegate(typeof(Func<CCSPlayerPawnBase, QAngle>), eyeAnglesProp.GetMethod);
                    return pawn => pawn == null ? new QAngle() : (getter(pawn) ?? pawn.AbsRotation);
                }

                var eyeRotationProp = pawnType.GetProperty("EyeRotation", BindingFlags.Public | BindingFlags.Instance);
                if (eyeRotationProp?.GetMethod != null && typeof(QAngle).IsAssignableFrom(eyeRotationProp.PropertyType))
                {
                    var getter = (Func<CCSPlayerPawnBase, QAngle>)Delegate.CreateDelegate(typeof(Func<CCSPlayerPawnBase, QAngle>), eyeRotationProp.GetMethod);
                    return pawn => pawn == null ? new QAngle() : (getter(pawn) ?? pawn.AbsRotation);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Warcraft] Warning: failed to resolve EyeAngles property ({ex.Message}). Falling back to AbsRotation.");
                PersistentLogger.Warn(nameof(Warcraft), $"Failed to resolve EyeAngles property ({ex.Message}). Falling back to AbsRotation.");
            }

            return DefaultAngle;
        }

        /// <summary>
        /// Draws a laser beam between two points with specified color, duration, and width.
        /// </summary>
        /// <param name="startPos">The starting position of the laser beam.</param>
        /// <param name="endPos">The ending position of the laser beam.</param>
        /// <param name="color">The color of the laser beam. Defaults to red if not specified.</param>
        /// <param name="duration">The duration for which the laser beam will be visible.</param>
        /// <param name="width">The width of the laser beam.</param>
        /// <returns>Returns the created CBeam object or null if creation failed.</returns>
        static public CBeam DrawLaserBetween(Vector startPos, Vector endPos, Color? color = null, float duration = 1, float width = 2)
        {
            CBeam beam = CreateEntityByNameSafe<CBeam>("beam");
            if (beam == null) return null;

            beam.Render = color ?? Color.Red;
            beam.Width = width;

            beam.Teleport(startPos, new QAngle(), new Vector());
            beam.EndPos.X = endPos.X;
            beam.EndPos.Y = endPos.Y;
            beam.EndPos.Z = endPos.Z;
            beam.DispatchSpawn();
            WarcraftPlugin.Instance.AddTimer(duration, () => beam.RemoveIfValid(), TimerFlags.STOP_ON_MAPCHANGE);
            return beam;
        }

        /// <summary>
        /// Gets the world eye position of the player.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="offset">Optional offset to add to the eye position.</param>
        /// <returns>Returns a Vector representing the eye height of the player.</returns>
        public static Vector EyePosition(this CCSPlayerController player, float offset = 0)
        {
            var pawn = player?.PlayerPawn?.Value;
            if (pawn == null) return new Vector();
            return pawn.AbsOrigin.Clone().Add(z: player.EyeHeight() + offset);
        }

        public static QAngle GetEyeAngles(this CCSPlayerPawn pawn)
        {
            if (pawn == null) return new QAngle();
            try
            {
                return EyeAnglesResolver.Value(pawn) ?? pawn.AbsRotation;
            }
            catch
            {
                return pawn.AbsRotation;
            }
        }

        public static QAngle GetEyeAngles(this CCSPlayerController player)
        {
            return player?.PlayerPawn?.Value?.GetEyeAngles() ?? new QAngle();
        }

        /// <summary>
        /// Gets the world eye position of a pawn. Useful when only pawn handles are available.
        /// </summary>
        /// <param name="pawn">The pawn instance.</param>
        /// <param name="offset">Optional height offset.</param>
        public static Vector EyePosition(this CCSPlayerPawn pawn, float offset = 0)
        {
            if (pawn == null) return new Vector();
            var viewOffset = pawn.ViewOffset?.Z ?? 0f;
            return pawn.AbsOrigin.Clone().Add(z: viewOffset + offset);
        }

        /// <summary>
        /// Gets the eye height of the player.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <returns>Returns the eye height of the player.</returns>
        public static float EyeHeight(this CCSPlayerController player)
        {
            return player?.PlayerPawn?.Value?.ViewOffset?.Z ?? 0f;
        }

        public static bool TryGetPawn(this CCSPlayerController player, out CCSPlayerPawn pawn)
        {
            pawn = null;
            if (player == null || !player.IsValid)
                return false;

            pawn = player.PlayerPawn?.Value;
            return pawn != null && pawn.IsValid;
        }

        public static bool TryGetAlivePawn(this CCSPlayerController player, out CCSPlayerPawn pawn)
        {
            pawn = null;
            return player != null && player.IsValid && player.PawnIsAlive && player.TryGetPawn(out pawn);
        }

        public static bool TryGetActiveWeapon(this CCSPlayerController player, out CBasePlayerWeapon activeWeapon)
        {
            activeWeapon = null;
            if (!player.TryGetAlivePawn(out var pawn))
                return false;

            activeWeapon = pawn.WeaponServices?.ActiveWeapon?.Value;
            return activeWeapon != null && activeWeapon.IsValid;
        }

        public static string GetCustomNameSafe(this CBasePlayerWeapon weapon)
        {
            return weapon?.AttributeManager?.Item?.CustomName;
        }

        /// <summary>
        /// Spawns a particle system at the specified position with a given particle effect name and duration.
        /// </summary>
        /// <param name="pos">The position to spawn the particle system.</param>
        /// <param name="particleName">The name of the particle effect.</param>
        /// <param name="duration">The duration for which the particle system will be active.</param>
        /// <returns>Returns the created CParticleSystem object or null if creation failed.</returns>
        public static CParticleSystem SpawnParticle(Vector pos, string particleName, float duration = 5)
        {
            CParticleSystem particle = CreateEntityByNameSafe<CParticleSystem>("info_particle_system");
            if (particle == null) return null;
            particle.EffectName = particleName;
            particle.Teleport(pos, new QAngle(), new Vector());
            particle.StartActive = true;
            particle.DispatchSpawn();

            WarcraftPlugin.Instance.AddTimer(duration, () => particle?.RemoveIfValid(), TimerFlags.STOP_ON_MAPCHANGE);

            return particle;
        }

        /// <summary>
        /// Spawns an explosion at the specified position with given damage and radius.
        /// </summary>
        /// <param name="pos">The position to spawn the explosion.</param>
        /// <param name="damage">The damage caused by the explosion.</param>
        /// <param name="radius">The radius of the explosion.</param>
        /// <param name="attacker">The player controller who caused the explosion.</param>
        /// <param name="killFeedIcon">The icon to display in the kill feed. Attacker must be set</param>
        public static void SpawnExplosion(Vector pos, float damage, float radius, CCSPlayerController attacker = null, KillFeedIcon? killFeedIcon = null)
        {
            var heProjectile = CreateEntityByNameSafe<CHEGrenadeProjectile>("hegrenade_projectile");
            if (heProjectile == null) return;
            var spawnPos = pos.Clone().Add(z: 10);
            heProjectile.TicksAtZeroVelocity = 100;
            heProjectile.Damage = damage;
            heProjectile.DmgRadius = radius;
            heProjectile.Teleport(spawnPos, new QAngle(), new Vector(0, 0, -10));
            heProjectile.DispatchSpawn();

            var attackerPawn = attacker?.PlayerPawn?.Value;
            if (attackerPawn != null && attackerPawn.IsValid)
            {
                heProjectile.AcceptInput("InitializeSpawnFromWorld", attackerPawn, attackerPawn, "");
                Schema.SetSchemaValue(heProjectile.Handle, "CBaseGrenade", "m_hThrower", attacker.PlayerPawn.Raw); //Fixes killfeed
            }

            heProjectile.DetonateTime = 0;
            if (killFeedIcon != null) attacker?.GetWarcraftPlayer()?.GetClass()?.SetKillFeedIcon(killFeedIcon);
        }

        /// <summary>
        /// Spawns a smoke grenade at the specified position with given color.
        /// </summary>
        /// <param name="pos">The position to spawn the smoke grenade.</param>
        /// <param name="attacker">The player pawn who caused the smoke grenade.</param>
        /// <param name="color">The color of the smoke.</param>
        /// <returns>Returns the created CSmokeGrenadeProjectile object.</returns>
        public static CSmokeGrenadeProjectile SpawnSmoke(Vector pos, CCSPlayerPawn attacker, Color color)
        {
            return SpawnInstantSmoke(pos, attacker, color);
        }

        public static CSmokeGrenadeProjectile SpawnInstantSmoke(Vector pos, CCSPlayerPawn attacker, Color color)
        {
            var smokeProjectile = CreateEntityByNameSafe<CSmokeGrenadeProjectile>("smokegrenade_projectile");
            if (smokeProjectile == null)
            {
                PersistentLogger.Warn(nameof(Warcraft), "Failed to create instant smoke projectile.");
                return null;
            }

            var spawnPos = pos.Clone().Add(z: 5);
            smokeProjectile.Teleport(spawnPos, new QAngle(), Vector.Zero);

            if (attacker != null && attacker.IsValid)
            {
                if (attacker.Controller?.Value is CCSPlayerController thrower && thrower.PlayerPawn != null)
                {
                    smokeProjectile.Thrower.Raw = thrower.PlayerPawn.Raw;
                }
            }

            smokeProjectile.SmokeColor.X = color.R;
            smokeProjectile.SmokeColor.Y = color.G;
            smokeProjectile.SmokeColor.Z = color.B;
            SetSmokeDetonationPosition(smokeProjectile, spawnPos);
            smokeProjectile.DispatchSpawn();
            smokeProjectile.AcceptInput("InitializeSpawnFromWorld");
            ForceSmokeDetonation(smokeProjectile, spawnPos);

            Server.NextFrame(() => ForceSmokeDetonation(smokeProjectile, spawnPos));

            return smokeProjectile;
        }

        private static void ForceSmokeDetonation(CSmokeGrenadeProjectile smokeProjectile, Vector pos)
        {
            if (smokeProjectile == null || !smokeProjectile.IsValid)
                return;

            try
            {
                SetSmokeDetonationPosition(smokeProjectile, pos);
                smokeProjectile.DetonateTime = 0;
                smokeProjectile.AcceptInput("InitializeSpawnFromWorld");
                smokeProjectile.AcceptInput("Detonate");
            }
            catch (Exception ex)
            {
                PersistentLogger.Warn(nameof(Warcraft), $"Failed to force instant smoke detonation: {ex.Message}");
            }
        }

        private static void SetSmokeDetonationPosition(CSmokeGrenadeProjectile smokeProjectile, Vector position)
        {
            var detonationPosition = smokeProjectile.SmokeDetonationPos;
            detonationPosition.X = position.X;
            detonationPosition.Y = position.Y;
            detonationPosition.Z = position.Z;
        }

        /// <summary>
        /// Emits a sound from the specified entity.
        /// </summary>
        /// <param name="entity">The entity emitting the sound.</param>
        /// <param name="soundpath">The path to the sound file.</param>
        /// <param name="pitch">The pitch of the sound.</param>
        /// <param name="volume">The volume of the sound.</param>
        /// <param name="delay">The delay before the sound is played.</param>
        public static void EmitSound(this CBaseEntity entity, string soundpath, int pitch = 1, float volume = 1, float delay = 0)
        {
            if (entity == null || !entity.IsValid || string.IsNullOrWhiteSpace(soundpath))
                return;

            void PlaySound()
            {
                if (entity == null || !entity.IsValid)
                    return;

                try
                {
                    entity.EmitSound(soundpath, null, volume, pitch);
                }
                catch (Exception ex)
                {
                    PersistentLogger.Error(nameof(EmitSound), $"Failed to emit sound '{soundpath}'.", ex, mirrorConsole: false);
                }
            }

            if (delay > 0 && WarcraftPlugin.Instance != null)
            {
                WarcraftPlugin.Instance.AddTimer(delay, PlaySound, TimerFlags.STOP_ON_MAPCHANGE);
                return;
            }

            PlaySound();
        }

        /// <summary>
        /// Attaches a child entity to a specified parent entity.
        /// </summary>
        /// <param name="childEntity">The child entity.</param>
        /// <param name="parentEntity">The parent entity.</param>
        public static void SetParent(this CBaseEntity childEntity, CBaseEntity parentEntity)
        {
            if (childEntity?.IsValid != true || parentEntity?.IsValid != true || childEntity.AbsOrigin is not { } childOrigin)
                return;

            var origin = childOrigin.Clone();
            childEntity.AcceptInput("SetParent", activator: parentEntity, value: "!activator");
            childEntity.Teleport(origin, (QAngle?)null, null);
        }

        /// <summary>
        /// Attaches a child entity to a specified parent entity with an optional offset and rotation.
        /// </summary>
        /// <param name="childEntity">The child entity to set the parent for.</param>
        /// <param name="parentEntity">The parent entity to set.</param>
        /// <param name="offset">Optional offset from the parent's origin.</param>
        /// <param name="rotation">Optional rotation relative to the parent's rotation.</param>
        public static void SetParent(this CBaseEntity childEntity, CBaseEntity parentEntity, Vector offset = null, QAngle rotation = null)
        {
            if (childEntity?.IsValid != true || parentEntity?.IsValid != true) return;

            var position = offset == null ? null : parentEntity.AbsOrigin?.Clone().Add(x: offset.X, y: offset.Y, z: offset.Z);
            childEntity.Teleport(position, rotation, null);
            childEntity.SetParent(parentEntity);
        }

        /// <summary>
        /// Sets the health of the player controller's pawn.
        /// </summary>
        /// <param name="controller">The player controller.</param>
        /// <param name="health">The health value to set. Defaults to 100.</param>
        public static void SetHp(this CCSPlayerController controller, int health = 100)
        {
            if (controller == null || !controller.IsValid || !controller.PawnIsAlive) return;
            var pawn = controller.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid) return;

            pawn.Health = health;

            SafeSetStateChanged(pawn, "CBaseEntity", "m_iHealth");
        }

        /// <summary>
        /// Sets the armor value of the player controller's pawn.
        /// </summary>
        /// <param name="controller">The player controller.</param>
        /// <param name="armor">The armor value to set. Defaults to 100.</param>
        public static void SetArmor(this CCSPlayerController controller, int armor = 100)
        {
            if (armor < 0 || controller == null || !controller.IsValid || !controller.PawnIsAlive) return;
            var pawn = controller.PlayerPawn?.Value;
            if (pawn == null || !pawn.IsValid) return;

            pawn.ArmorValue = armor;

            SafeSetStateChanged(pawn, "CCSPlayerPawn", "m_ArmorValue");
        }

        /// <summary>
        /// Returns true if the random roll succeeds against the supplied percentage.
        /// </summary>
        public static bool RollChance(float percent)
        {
            if (percent <= 0) return false;
            if (percent >= 100) return true;

            return RandomProvider.NextDouble() * 100f < percent;
        }

        /// <summary>
        /// Returns true if the random roll succeeds given numerator/denominator (e.g., 1/3 chance).
        /// </summary>
        public static bool RollFraction(int numerator, int denominator)
        {
            if (denominator <= 0 || numerator <= 0) return false;
            return RandomProvider.Next(denominator) < numerator;
        }

        /// <summary>
        /// Gives the specified weapon to the player and wraps it in the desired type.
        /// </summary>
        /// <typeparam name="T">Weapon wrapper type (must inherit CBasePlayerWeapon).</typeparam>
        /// <param name="player">Target player.</param>
        /// <param name="designerName">Designer name (e.g., weapon_molotov).</param>
        /// <returns>The wrapped weapon instance or null if creation fails.</returns>
        public static CBasePlayerWeapon GiveWeapon(this CCSPlayerController player, string designerName)
        {
            if (player == null || !player.IsValid || string.IsNullOrWhiteSpace(designerName))
                return null;

            try
            {
                var handle = player.GiveNamedItem(designerName);
                if (handle == IntPtr.Zero)
                    return null;

                return new CBasePlayerWeapon(handle);
            }
            catch
            {
                return null;
            }
        }

        public static T GiveWeapon<T>(this CCSPlayerController player, string designerName) where T : CBasePlayerWeapon
        {
            var baseWeapon = GiveWeapon(player, designerName);
            if (baseWeapon == null)
                return null;

            try
            {
                return Activator.CreateInstance(typeof(T), baseWeapon.Handle) as T;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Sets the color of the entity.
        /// </summary>
        /// <param name="entity">The entity to set the color for.</param>
        /// <param name="color">The color to set.</param>
        public static void SetColor(this CBaseModelEntity entity, Color color)
        {
            if (entity == null || !entity.IsValid) return;

            entity.Render = color;
            SafeSetStateChanged(entity, "CBaseModelEntity", "m_clrRender");
        }

        /// <summary>
        /// Spawns a newly created model/physics entity using Source 2 CEntityKeyValues("model", modelPath)
        /// so CPhysicsProp::Spawn receives its collision model upfront without calling SetModel while EF_IN_STAGING_LIST is set
        /// (which otherwise triggers skeletoninstance.cpp:5405 assertion + 300-400ms Steam minidump frame spikes).
        /// </summary>
        public static void DispatchSpawnWithModel(this CBaseModelEntity entity, string modelPath) =>
            DispatchSpawnWithModel(entity, modelPath, null);

        internal static void DispatchSpawnWithModel(this CBaseModelEntity entity, string modelPath, CCSPlayerController? owner)
        {
            using var debug = DebugTrace.Begin(owner);
            if (entity == null || !entity.IsValid)
            {
                debug.Log(DebugCategory.Models, "model.spawn", "rejected", "invalid_entity", new(Asset: ModelAsset(modelPath)));
                return;
            }

            var tracked = debug.Includes(DebugCategory.Models);
            var data = tracked ? ModelDetails(entity, modelPath, inspectModel: false) : default;
            var started = tracked ? Stopwatch.GetTimestamp() : 0;
            debug.Log(DebugCategory.Models, "model.spawn", "requested", "dispatch_spawn", data);
            try
            {
                if (string.IsNullOrWhiteSpace(modelPath))
                    entity.DispatchSpawn();
                else
                {
                    var kv = new CEntityKeyValues();
                    kv.SetString("model", modelPath);
                    entity.DispatchSpawn(kv);
                }
            }
            catch
            {
                debug.Log(DebugCategory.Models, "model.spawn", "failed", "native_exception", data, started);
                throw;
            }
            if (tracked)
            {
                var after = ModelDetails(entity, modelPath, inspectModel: true);
                debug.Log(DebugCategory.Models, "model.spawn", after.Entity.HasValue ? "returned" : "failed",
                    after.Entity.HasValue ? "entity_valid" : "entity_invalid_after_spawn", after, started);
            }
        }

        internal static void SetModelTracked(this CBaseModelEntity entity, string modelPath, CCSPlayerController? owner)
        {
            using var debug = DebugTrace.Begin(owner);
            if (!debug.Includes(DebugCategory.Models))
            {
                entity.SetModel(modelPath);
                return;
            }
            var data = ModelDetails(entity, modelPath, inspectModel: true);
            data = data with { PreviousModel = data.ObservedModel, ObservedModel = null };
            var started = Stopwatch.GetTimestamp();
            debug.Log(DebugCategory.Models, "model.assign", "requested", "set_model", data);
            try
            {
                entity.SetModel(modelPath);
            }
            catch
            {
                debug.Log(DebugCategory.Models, "model.assign", "failed", "native_exception", data, started);
                throw;
            }
            var after = ModelDetails(entity, modelPath, inspectModel: true);
            debug.Log(DebugCategory.Models, "model.assign", after.Entity.HasValue ? "returned" : "failed",
                after.Entity.HasValue ? "entity_valid" : "entity_invalid_after_assignment",
                after with { PreviousModel = data.PreviousModel }, started);
        }

        internal static string? ModelAsset(string? path) =>
            path is { Length: > 0 and <= 256 } && path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) &&
            !Path.IsPathRooted(path) && !path.Contains("..", StringComparison.Ordinal) ? path : null;

        private static DebugDetails ModelDetails(CBaseModelEntity entity, string? requested, bool inspectModel)
        {
            var asset = ModelAsset(requested);
            if (entity?.IsValid != true)
                return new(Asset: asset);
            var index = (int)entity.Index;
            var type = entity.DesignerName;
            string? model = null;
            if (inspectModel)
            {
                try
                {
                    model = ModelAsset(entity.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState?.ModelName);
                }
                catch (InvalidOperationException)
                {
                    // A model may not have a scene node yet.
                }
            }
            return new(Entity: index, EntityType: type, Asset: asset, ObservedModel: model);
        }

        public static bool SafeSetStateChanged(CBaseEntity entity, string className, string fieldName, int extraOffset = 0)
        {
            if (entity == null || !entity.IsValid)
                return false;

            try
            {
                Utilities.SetStateChanged(entity, className, fieldName, extraOffset);
                return true;
            }
            catch (Exception ex)
            {
                PersistentLogger.Warn(nameof(SafeSetStateChanged), $"Skipped invalid state change {className}.{fieldName}: {ex.Message}", mirrorConsole: false);
                return false;
            }
        }

        /// <summary>
        /// Checks if the player is an ally of another player based on their team numbers.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="otherPlayer">The other player controller to compare against.</param>
        /// <returns>True if the player is an ally of the other player, otherwise false.</returns>
        public static bool AllyOf(this CCSPlayerController player, CCSPlayerController otherPlayer)
        {
            if (player == null || !player.IsValid || otherPlayer == null || !otherPlayer.IsValid) return false;
            var pawnA = player.PlayerPawn?.Value;
            var pawnB = otherPlayer.PlayerPawn?.Value;
            if (pawnA != null && pawnA.IsValid && pawnB != null && pawnB.IsValid)
                return pawnA.TeamNum == pawnB.TeamNum;

            return player.Team == otherPlayer.Team && player.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist;
        }

        /// <summary>
        /// Sets the scale of the skeleton instance of the entity's body component.
        /// </summary>
        /// <param name="entity">The entity whose skeleton instance scale is to be set.</param>
        /// <param name="scale">The scale value to set.</param>
        public static void SetScale(this CBaseModelEntity entity, float scale)
        {
            if (entity == null || !entity.IsValid) return;

            var skeletonInstance = entity.CBodyComponent?.SceneNode?.GetSkeletonInstance();
            if (skeletonInstance != null)
            {
                entity.AcceptInput("SetScale", null, null, scale.ToString(CultureInfo.InvariantCulture));
                skeletonInstance.Scale = scale;
                Server.NextFrame(() =>
                {
                    SafeSetStateChanged(entity, "CBaseEntity", "m_CBodyComponent");
                });
            }
        }

        public static float Distance(Vector origin, Vector target)
        {
            if (origin == null || target == null)
                return float.MaxValue;

            var dx = origin.X - target.X;
            var dy = origin.Y - target.Y;
            var dz = origin.Z - target.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public static float HorizontalDistance(Vector origin, Vector target)
        {
            if (origin == null || target == null)
                return float.MaxValue;

            var dx = origin.X - target.X;
            var dy = origin.Y - target.Y;
            return MathF.Sqrt(dx * dx + dy * dy);
        }

        public static Vector GetForwardVector(QAngle angle)
        {
            var forward = new Vector();
            NativeAPI.AngleVectors(angle.Handle, forward.Handle, nint.Zero, nint.Zero);
            return forward;
        }

        public static void ApplyVelocity(this CCSPlayerPawn pawn, Vector velocity)
        {
            using var debug = DebugTrace.BeginPawn(pawn);
            if (pawn == null || !pawn.IsValid || velocity == null)
            {
                debug.Log(DebugCategory.Functions, "movement.velocity", "rejected", "invalid_pawn_or_velocity");
                return;
            }

            var started = debug.Includes(DebugCategory.Functions) ? Stopwatch.GetTimestamp() : 0;
            try
            {
                pawn.Teleport(null, null, velocity);
            }
            catch
            {
                debug.Log(DebugCategory.Functions, "movement.velocity", "failed", "native_exception", started: started);
                throw;
            }
            if (started != 0)
                debug.Log(DebugCategory.Functions, "movement.velocity", "returned", "teleport_velocity",
                    new(Entity: (int)pawn.Index, X: velocity.X, Y: velocity.Y, Z: velocity.Z), started);
        }

        public static void ApplyVelocity(this CCSPlayerController player, Vector velocity)
        {
            if (player?.TryGetAlivePawn(out var pawn) == true)
                pawn.ApplyVelocity(velocity);
        }

        /// <summary>
        /// Plays a local sound for the player.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="soundPath">The path to the sound file.</param>
        /// <param name="volume">Optional volume scalar between 0-1. Defaults to 1 (full volume).</param>
        public static void PlayLocalSound(this CCSPlayerController player, string soundPath, float volume = 1f)
        {
            if (player == null || !player.IsValid || player.IsBot) return;

            var clampedVolume = Math.Clamp(volume, 0f, 1f);
            var command = clampedVolume < 0.999f
                ? $"playvol {soundPath} {clampedVolume.ToString("0.00", CultureInfo.InvariantCulture)}"
                : $"play {soundPath}";

            player.ExecuteClientCommand(command);
        }

        /// <summary>
        /// Applies an adrenaline surge effect to the player, boosting their health for a specified duration.
        /// </summary>
        /// <param name="player">The player controller to apply the effect to.</param>
        /// <param name="duration">The duration of the adrenaline surge effect in seconds. Default is 5 seconds.</param>
        public static void AdrenalineSurgeEffect(this CCSPlayerController player, float duration = 5f)
        {
            if (!player.IsAlive()) return;

            player.PlayerPawn.Value.HealthShotBoostExpirationTime = Server.CurrentTime + duration;
            SafeSetStateChanged(player.PlayerPawn.Value, "CCSPlayerPawn", "m_flHealthShotBoostExpirationTime");
        }

        /// <summary>
        /// Calculates the velocity vector away from the player based on the given speed.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="speed">The speed of the velocity.</param>
        /// <returns>Returns a Vector representing the velocity away from the player.</returns>
        public static Vector CalculateVelocityAwayFromPlayer(this CCSPlayerController player, int speed)
        {
            var pawn = player.PlayerPawn.Value;
            var eyeAngles = pawn.GetEyeAngles();
            float yawAngleRadians = (float)(eyeAngles.Y * Math.PI / 180.0);
            float pitchAngleRadians = (float)(eyeAngles.X * Math.PI / 180.0);
            float horizontalSpeed = (float)(Math.Cos(pitchAngleRadians) * speed);

            float yawCos = (float)(Math.Cos(yawAngleRadians) * horizontalSpeed);
            float yawSin = (float)(Math.Sin(yawAngleRadians) * horizontalSpeed);
            float pitchSin = (float)(Math.Sin(pitchAngleRadians) * -speed);

            return new Vector(yawCos, yawSin, pitchSin);
        }

        /// <summary>
        /// Calculates the position in front of the player based on the given distance, height, and horizontal offset.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="distance">The distance in front of the player.</param>
        /// <param name="height">The height offset from the player's position.</param>
        /// <param name="horizontalOffset">The horizontal offset from the player's position.</param>
        /// <returns>Returns a Vector representing the position in front of the player.</returns>
        public static Vector CalculatePositionInFront(this CCSPlayerController player, float distance, float height, float horizontalOffset = 0)
        {
            return player.PlayerPawn.Value.CalculatePositionInFront(new Vector(distance, horizontalOffset, height));
        }

        /// <summary>
        /// Calculates the position in front of the player based on the given offset.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="offset">The offset vector.</param>
        /// <returns>Returns a Vector representing the position in front of the player.</returns>
        public static Vector CalculatePositionInFront(this CCSPlayerController player, Vector offset)
        {
            var pawn = player.PlayerPawn.Value ?? throw new InvalidOperationException("PlayerPawn is not set.");
            float yawAngle = pawn.GetEyeAngles().Y;
            return player.PlayerPawn.Value.CalculatePositionInFront(offset, yawAngle);
        }

        /// <summary>
        /// Calculates the position in front of the entity based on the given offset and yaw angle.
        /// </summary>
        /// <param name="entity">The entity.</param>
        /// <param name="offset">The offset vector.</param>
        /// <param name="yawAngle">The yaw angle. If null, the entity's current yaw angle is used.</param>
        /// <returns>Returns a Vector representing the position in front of the entity.</returns>
        public static Vector CalculatePositionInFront(this CBaseModelEntity entity, Vector offset, float? yawAngle = null)
        {
            yawAngle ??= entity.AbsRotation.Y;
            float yawAngleRadians = (float)(yawAngle * Math.PI / 180.0);

            float offsetX = offset.X * MathF.Cos(yawAngleRadians) - offset.Y * MathF.Sin(yawAngleRadians);
            float offsetY = offset.X * MathF.Sin(yawAngleRadians) + offset.Y * MathF.Cos(yawAngleRadians);

            var positionInFront = new Vector
            {
                X = entity.AbsOrigin.X + offsetX,
                Y = entity.AbsOrigin.Y + offsetY,
                Z = entity.AbsOrigin.Z + offset.Z
            };

            return positionInFront;
        }

        /// <summary>
        /// Calculates the travel velocity vector from position A to position B over the given time duration.
        /// </summary>
        /// <param name="positionA">The starting position.</param>
        /// <param name="positionB">The ending position.</param>
        /// <param name="timeDuration">The time duration for the travel.</param>
        /// <returns>Returns a Vector representing the travel velocity.</returns>
        public static Vector CalculateTravelVelocity(Vector positionA, Vector positionB, float timeDuration)
        {
            Vector directionVector = positionB - positionA;
            float distance = directionVector.Length();

            if (timeDuration == 0)
            {
                timeDuration = 1;
            }

            float velocityMagnitude = distance / timeDuration;

            if (distance != 0)
            {
                directionVector /= distance;
            }

            Vector velocityVector = directionVector * velocityMagnitude;

            return velocityVector;
        }

        /// <summary>
        /// Checks if the player is behind another player based on their eye angles.
        /// </summary>
        /// <param name="player">The player to check.</param>
        /// <param name="anotherPlayer">The player to compare against.</param>
        /// <returns>True if the player is behind another given player, otherwise false.</returns>
        public static bool IsBehind(this CCSPlayerController player, CCSPlayerController anotherPlayer)
        {
            var behindAngle = player.PlayerPawn.Value.GetEyeAngles().Y;
            var infrontAngle = anotherPlayer.PlayerPawn.Value.GetEyeAngles().Y;

            return Geometry.AngleDeltaDegrees(behindAngle, infrontAngle) <= 50;
        }

        /// <summary>
        /// Disables the movement of the player.
        /// </summary>
        /// <param name="player">The player controller whose movement is to be disabled.</param>
        public static void DisableMovement(this CCSPlayerController player)
        {
            if (!player.TryGetAlivePawn(out var pawn)) return;
            pawn.MoveType = MoveType_t.MOVETYPE_NONE;
            Schema.SetSchemaValue(pawn.Handle, "CBaseEntity", "m_nActualMoveType", (byte)MoveType_t.MOVETYPE_NONE);
            SafeSetStateChanged(pawn, "CBaseEntity", "m_MoveType");
        }

        /// <summary>
        /// Enables the movement of the player.
        /// </summary>
        /// <param name="player">The player controller whose movement is to be enabled.</param>
        public static void EnableMovement(this CCSPlayerController player)
        {
            if (!player.TryGetAlivePawn(out var pawn)) return;
            pawn.MoveType = MoveType_t.MOVETYPE_WALK;
            Schema.SetSchemaValue(pawn.Handle, "CBaseEntity", "m_nActualMoveType", (byte)MoveType_t.MOVETYPE_WALK);
            SafeSetStateChanged(pawn, "CBaseEntity", "m_MoveType");
        }

        /// <summary>
        /// Blinds the player by displaying a fade effect with the specified duration and color.
        /// </summary>
        /// <param name="player">The player controller to blind.</param>
        /// <param name="duration">The duration of the fade effect in seconds.</param>
        /// <param name="color">The color of the fade effect.</param>
        public static void Blind(this CCSPlayerController player, float duration, Color color)
        {
            if (player == null || !player.IsValid || player.IsBot) return;

            var fadeMsg = UserMessage.FromPartialName("Fade");
            fadeMsg.SetInt("duration", Convert.ToInt32(duration * 512));
            fadeMsg.SetInt("hold_time", Convert.ToInt32(duration * 512));

            int flag = 0x0001 | 0x0010; // FADE_IN with PURGE
            fadeMsg.SetInt("flags", flag);
            fadeMsg.SetInt("color", color.R | color.G << 8 | color.B << 16 | color.A << 24);
            fadeMsg.Send(player);
        }

        /// <summary>
        /// Removes the blind effect from the player by displaying a fade-out effect.
        /// </summary>
        /// <param name="player">The player controller to unblind.</param>
        public static void Unblind(this CCSPlayerController player)
        {
            if (player == null || !player.IsValid || player.IsBot) return;

            var fadeMsg = UserMessage.FromPartialName("Fade");
            fadeMsg.SetInt("duration", 0);
            fadeMsg.SetInt("hold_time", 0);
            fadeMsg.SetInt("flags", 0x0002); // FADE_OUT
            fadeMsg.SetInt("color", 0);
            fadeMsg.Send(player);
        }

        /// <summary>
        /// Inflicts damage to the player from an attacker, with an optional inflictor.
        /// </summary>
        /// <param name="victim">The player receiving the damage.</param>
        /// <param name="damage">The amount of damage to inflict.</param>
        /// <param name="attacker">The player causing the damage.</param>
        /// <param name="killFeedIcon">The icon to display in the kill feed. Attacker must be set</param>
        /// <param name="inflictor">The entity causing the damage, if different from the attacker.</param>
        /// <param name="penetrationKill">Indicates if the damage was caused by a penetration.</param>
        public static unsafe void TakeDamage(this CCSPlayerController victim, float damage, CCSPlayerController attacker,
            KillFeedIcon? killFeedIcon = null, CCSPlayerController inflictor = null, bool penetrationKill = false,
            string abilityName = null, DamageTypes damageType = DamageTypes.Generic,
            DamageKind damageKind = DamageKind.AbilityDirect)
        {
            using var debug = DebugTrace.Begin(attacker ?? victim);
            var started = debug.Includes(DebugCategory.Functions) ? Stopwatch.GetTimestamp() : 0;
            if (victim == null || !victim.IsValid)
            {
                debug.Log(DebugCategory.Functions, "damage.scripted", "rejected", "invalid_victim");
                return;
            }

            var victimPawn = victim.Pawn?.Value;
            if (victimPawn == null || !victimPawn.IsValid)
            {
                debug.Log(DebugCategory.Functions, "damage.scripted", "rejected", "invalid_pawn");
                return;
            }

            if (PersistentLogger.TryClaimBreadcrumbSlot(nameof(TakeDamage), "enter", throttleMs: 250, out var enterTs))
            {
                var attackerLabel = attacker?.IsValid == true ? attacker.PlayerName : "world";
                PersistentLogger.WriteClaimedBreadcrumb(
                    nameof(TakeDamage),
                    $"Entering scripted damage path ({damageKind}) for victim='{victim.PlayerName}' attacker='{attackerLabel}' damage={damage}.",
                    enterTs);
            }

            var healthBefore = victimPawn.Health;
            var armorBefore = (victimPawn as CCSPlayerPawn)?.ArmorValue ?? 0;
            var size = _cachedTakeDamageInfoSize > 0
                ? _cachedTakeDamageInfoSize
                : (_cachedTakeDamageInfoSize = Schema.GetClassSize("CTakeDamageInfo"));
            const int attackerInfoOffset = 0x98;
            if (size < attackerInfoOffset + Marshal.SizeOf<Struct.CAttackerInfo>())
            {
                debug.Log(DebugCategory.Functions, "damage.scripted", "failed", "native_layout_invalid",
                    new(Amount: damage), started);
                PersistentLogger.Error(nameof(TakeDamage), $"CTakeDamageInfo size {size} cannot contain the attacker metadata.");
                if (damage > 0)
                    ApplyDirectDamageFallback(victim, victimPawn, damage);
                return;
            }

            var ptr = Marshal.AllocHGlobal(size);
            var previousDamageKind = _activeScriptedDamageKind;
            var previousBlockedByPreHook = _scriptedDamageBlockedByPreHook;
            bool blockedByPreHook = false;

            try
            {
                NativeMemory.Clear((void*)ptr, (nuint)size);

                var damageInfo = new CTakeDamageInfo(ptr);
                var effectiveAttacker = attacker != null && attacker.IsValid ? attacker : null;
                var attackerInfoSource = effectiveAttacker ?? victim;
                var attackerInfo = new Struct.CAttackerInfo(attackerInfoSource);

                Marshal.StructureToPtr(attackerInfo, ptr + attackerInfoOffset, false);

                var attackerPawnRaw = effectiveAttacker?.Pawn?.Raw ?? victim.Pawn.Raw;
                var inflictorRaw = inflictor?.IsValid == true ? (inflictor.Pawn?.Raw ?? attackerPawnRaw) : attackerPawnRaw;

                damageInfo.Inflictor.Raw = inflictorRaw;
                damageInfo.Attacker.Raw = attackerPawnRaw;

                damageInfo.Damage = damage;
                damageInfo.NumObjectsPenetrated = penetrationKill ? 1 : 0;

                if (damageType != DamageTypes.Generic)
                {
                    damageInfo.BitsDamageType = (DamageTypes_t)damageType;
                }

                var attackerClass = effectiveAttacker?.GetWarcraftPlayer()?.GetClass();

                if (killFeedIcon != null && victim.PlayerPawn?.Value != null)
                {
                    var isLethalDamage = (victim.PlayerPawn.Value.Health - damage) <= 0;
                    attackerClass?.SetKillFeedIcon(isLethalDamage ? killFeedIcon : null);
                }

                if (!string.IsNullOrEmpty(abilityName) && damage > 0)
                {
                    if (effectiveAttacker != null && effectiveAttacker.IsValid)
                        effectiveAttacker.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.health.attacker", damage, abilityName]}");
                    if (victim.IsValid)
                        victim.PrintToChat($" {WarcraftPlugin.Instance.Localizer["bonus.damage.health.victim", damage, abilityName]}");
                }

                PersistentLogger.Breadcrumb(nameof(TakeDamage), "invoke", "Invoking native TakeDamage function.", throttleMs: 250);
                var pendingAttackerHandle = (effectiveAttacker ?? victim).Handle;
                var pendingToken = EnqueuePendingScriptedHurt(pendingAttackerHandle, victim.Handle, Server.CurrentTime, damageKind);
                bool nativeDealtDamage = false;
                _activeScriptedDamageKind = damageKind;
                _scriptedDamageBlockedByPreHook = false;
                try
                {
                    TakeDamageInvoker.Value?.Invoke(victimPawn, damageInfo);
                    blockedByPreHook = _scriptedDamageBlockedByPreHook;
                    nativeDealtDamage = !blockedByPreHook &&
                        victimPawn.IsValid &&
                        (victimPawn.Health < healthBefore || ((victimPawn as CCSPlayerPawn)?.ArmorValue ?? 0) < armorBefore);
                }
                catch
                {
                    debug.Log(DebugCategory.Functions, "damage.scripted", "failed", "native_exception",
                        new(Amount: damage), started);
                    throw;
                }
                finally
                {
                    if (!nativeDealtDamage)
                    {
                        CancelPendingScriptedHurt(pendingToken);
                    }
                }
            }
            finally
            {
                _activeScriptedDamageKind = previousDamageKind;
                _scriptedDamageBlockedByPreHook = previousBlockedByPreHook;
                Marshal.FreeHGlobal(ptr);
            }

            var armorAfter = (victimPawn as CCSPlayerPawn)?.ArmorValue ?? 0;
            var fallback = damage > 0 && !blockedByPreHook && victimPawn.IsValid && victim.IsValid && victim.PawnIsAlive &&
                victimPawn.Health >= healthBefore && armorAfter >= armorBefore;
            if (fallback)
            {
                PersistentLogger.Warn(nameof(TakeDamage), $"Native scripted damage did not reduce health for '{victim.PlayerName}'. Applying direct fallback.", mirrorConsole: false);
                ApplyDirectDamageFallback(victim, victimPawn, damage);
            }
            if (started != 0)
            {
                int? healthAfter = victimPawn.IsValid ? victimPawn.Health : null;
                int? currentArmor = victimPawn is CCSPlayerPawn playerPawn && playerPawn.IsValid ? playerPawn.ArmorValue : null;
                var changed = healthAfter < healthBefore || currentArmor < armorBefore;
                debug.Log(DebugCategory.Functions, "damage.scripted",
                    blockedByPreHook ? "rejected" : changed ? "applied" : "returned",
                    blockedByPreHook ? "damage_prevented" : fallback ? "direct_fallback" : changed ? "native_damage" : "no_observed_damage",
                    new(Target: victim.IsValid ? (int)victim.Index : null, Before: healthBefore, After: healthAfter,
                        ArmorBefore: armorBefore, ArmorAfter: currentArmor, Amount: damage), started);
            }
        }

        private static void ApplyDirectDamageFallback(CCSPlayerController victim, CBasePlayerPawn victimPawn, float damage)
        {
            if (victim == null || victimPawn == null || !victimPawn.IsValid)
                return;

            var newHealth = victimPawn.Health - (int)MathF.Ceiling(damage);
            victimPawn.Health = newHealth;
            SafeSetStateChanged(victimPawn, "CBaseEntity", "m_iHealth");

            if (newHealth > 0)
                return;

            Server.NextFrame(() =>
            {
                if (victimPawn == null || !victimPawn.IsValid)
                    return;

                victimPawn.CommitSuicide(false, true);
            });
        }

        /// <summary>
        /// Heals the specified player by a given amount, optionally indicating the healer and ability name.
        /// Displays chat messages to both the healed player and the healer (if provided).
        /// </summary>
        /// <param name="player">The player to heal.</param>
        /// <param name="amount">The amount of health to restore.</param>
        /// <param name="abilityName">The name of the ability used to heal (optional).</param>
        /// <param name="healer">The player who performed the healing (optional).</param>
        /// <returns>The actual amount of health restored, capped by MaxHealth.</returns>
        internal static int ComputeClampedHealTarget(int currentHealth, int maxHealth, int amount)
        {
            if (amount <= 0 || currentHealth >= maxHealth)
                return currentHealth;

            return Math.Min(currentHealth + amount, maxHealth);
        }

        public static int Heal(this CCSPlayerController player, int amount, string abilityName = null, CCSPlayerController healer = null)
        {
            if (amount <= 0 || !player.TryGetAlivePawn(out var pawn)) return 0;

            var targetHealth = ComputeClampedHealTarget(pawn.Health, pawn.MaxHealth, amount);
            var healAmount = Math.Max(0, targetHealth - pawn.Health);
            if (healAmount <= 0)
                return 0;

            player.SetHp(targetHealth);

            var abilitySuffix = string.IsNullOrEmpty(abilityName) ? "" : $"{ChatColors.Gold} [{abilityName}]";

            if (healer != null && healer != player)
            {
                player.PrintToChat($" {WarcraftPlugin.Instance.Localizer["player.healed", healAmount, healer.GetRealPlayerName()]}" + abilitySuffix);
                if (healer.IsValid)
                    healer.PrintToChat($" {WarcraftPlugin.Instance.Localizer["player.healed.healer", player.GetRealPlayerName(), healAmount]}" + abilitySuffix);
            }
            else
            {
                player.PrintToChat($" {ChatColors.Green}+{healAmount} HP" + abilitySuffix);
            }

            return healAmount;
        }

        /// <summary>
        /// Drops the weapon with the specified designer name from the player's inventory.
        /// </summary>
        /// <param name="player">The player dropping the weapon.</param>
        /// <param name="weaponName">The designer name of the weapon to drop.</param>
        public static void DropWeaponByDesignerName(this CCSPlayerController player, string weaponName)
        {
            var weaponServices = player?.PlayerPawn?.Value?.WeaponServices;
            if (weaponServices?.MyWeapons == null)
                return;

            var matchedWeapon = weaponServices.MyWeapons
                .FirstOrDefault(x => x != null && x.IsValid && x.Value?.DesignerName == weaponName);

            if (matchedWeapon != null && matchedWeapon.IsValid)
            {
                weaponServices.ActiveWeapon.Raw = matchedWeapon.Raw;
                player.DropActiveWeapon();
            }
        }

        /// <summary>
        /// Gets, drops, or removes the weapon in the specified gear slot from the player's inventory.
        /// </summary>
        /// <param name="player">The player whose weapon will be manipulated.</param>
        /// <param name="slot">The gear slot to target. If null, no specific slot is targeted.</param>
        /// <param name="action">The action to perform: "get", "drop", or "remove".</param>
        /// <returns>The CCSWeaponBase if action is "get", otherwise null.</returns>
        private static CCSWeaponBase HandleWeaponBySlot(this CCSPlayerController player, gear_slot_t? slot, string action)
        {
            var weaponServices = player.PlayerPawn.Value?.WeaponServices;
            if (weaponServices is null) return null;

            foreach (var weapon in weaponServices.MyWeapons)
            {
                if (weapon.IsValid && weapon.Value is { } w)
                {
                    var ccsWeapon = w.As<CCSWeaponBase>();
                    if (ccsWeapon?.IsValid == true && (!slot.HasValue || ccsWeapon.VData?.GearSlot == slot.Value))
                    {
                        switch (action)
                        {
                            case "get":
                                return ccsWeapon;
                            case "drop":
                                weaponServices.ActiveWeapon.Raw = weapon.Raw;
                                player.DropActiveWeapon();
                                return ccsWeapon;
                            case "remove":
                                weaponServices.ActiveWeapon.Raw = weapon.Raw;
                                player.DropActiveWeapon();
                                ccsWeapon.RemoveIfValid();
                                return null;
                        }
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Drops the weapon in the specified gear slot from the player's inventory.
        /// </summary>
        /// <param name="player">The player whose weapon will be dropped.</param>
        /// <param name="slot">The gear slot to drop the weapon from. If null, no specific slot is targeted.</param>
        public static void DropWeaponBySlot(this CCSPlayerController player, gear_slot_t? slot = null)
        {
            player.HandleWeaponBySlot(slot, "drop");
        }

        /// <summary>
        /// Removes the weapon in the specified gear slot from the player's inventory.
        /// </summary>
        /// <param name="player">The player whose weapon will have a weapon removed.</param>
        /// <param name="slot">The gear slot to remove the weapon from. If null, no specific slot is targeted.</param>
        public static void RemoveWeaponBySlot(this CCSPlayerController player, gear_slot_t? slot = null)
        {
            player.HandleWeaponBySlot(slot, "remove");
        }

        /// <summary>
        /// Gets the weapon in the specified gear slot from the player's inventory.
        /// </summary>
        /// <param name="player">The player whose weapon will be retrieved.</param>
        /// <param name="slot">The gear slot to get the weapon from. If null, no specific slot is targeted.</param>
        /// <returns>The CCSWeaponBase if found, otherwise null.</returns>
        public static CCSWeaponBase GetWeaponBySlot(this CCSPlayerController player, gear_slot_t? slot = null)
        {
            return player.HandleWeaponBySlot(slot, "get");
        }

        /// <summary>
        /// Removes the entity if it is valid.
        /// </summary>
        /// <param name="obj">The entity to remove.</param>
        public static void RemoveIfValid(this CBaseEntity obj)
            => RemoveIfValid(obj, null);

        internal static void RemoveIfValid(this CBaseEntity obj, CCSPlayerController? owner)
        {
            if (obj != null && obj.IsValid)
            {
                using var debug = DebugTrace.Begin(owner);
                if (obj is CBaseModelEntity model && debug.Includes(DebugCategory.Models))
                    debug.Log(DebugCategory.Models, "model.cleanup", "requested", "remove_entity",
                        ModelDetails(model, null, inspectModel: true));
                obj?.Remove();
            }
        }

        public static T CreateEntityByNameSafe<T>(string name) where T : CBaseEntity
        {
            using var debug = DebugTrace.Begin();
            var started = debug.Includes(DebugCategory.Functions) ? Stopwatch.GetTimestamp() : 0;
            var entity = Utilities.CreateEntityByName<T>(name);
            var valid = entity != null && entity.IsValid;
            if (started != 0)
                debug.Log(DebugCategory.Functions, "entity.create", valid ? "returned" : "failed",
                    valid ? "entity_valid" : "entity_invalid", new(Entity: valid ? (int)entity.Index : null, EntityType: name), started);
            return valid ? entity : null;
        }

        public static void NextFrameIfAlive(CCSPlayerController player, Action<CCSPlayerController, CCSPlayerPawn> action)
        {
            if (action == null)
                return;

            Server.NextFrame(() =>
            {
                if (player?.IsValid != true || !player.TryGetAlivePawn(out var pawn))
                    return;

                action(player, pawn);
            });
        }

        /// <summary>
        /// Checks if the player controller is valid and the pawn is alive.
        /// </summary>
        /// <param name="player">The player controller to check.</param>
        /// <returns>True if the player controller is valid and the pawn is alive, otherwise false.</returns>
        public static bool IsAlive(this CCSPlayerController player)
        {
            return player != null && player.IsValid && player.PawnIsAlive;
        }

        /// <summary>
        /// Checks if the player controller and pawn is valid.
        /// </summary>
        /// <param name="player">The player controller to check.</param>
        /// <returns>True if the player controller and pawn is valid</returns>
        public static bool IsValid(this CCSPlayerController player)
        {
            return player != null && player.IsValid && player.PlayerPawn != null && player.PlayerPawn.IsValid;
        }

        [GeneratedRegex(@"^\d+\s\[[^\]]+\]\s*")]
        private static partial Regex NamePrefixRegex();

        internal static string StripNamePrefix(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;

            var clean = rawName;
            while (NamePrefixRegex().IsMatch(clean))
            {
                clean = NamePrefixRegex().Replace(clean, string.Empty, 1);
            }

            return clean.Trim();
        }

        public static string GetRealPlayerName(this CCSPlayerController player)
        {
            if (player == null || !player.IsValid) return string.Empty;
            return StripNamePrefix(player.PlayerName);
        }

        /// <summary>
        /// Adjusts the brightness of the color by a specified factor.
        /// </summary>
        /// <param name="color">The original color.</param>
        /// <param name="factor">The factor by which to adjust the brightness. 1 is the original color, less than 1 darkens the color, and greater than 1 brightens the color. Max factor is 2.</param>
        /// <returns>Returns the adjusted color.</returns>
        public static Color AdjustBrightness(this Color color, float factor)
        {
            // Ensure the factor is between 0 (black) and 1 (original color) or higher
            factor = Math.Clamp(factor, 0f, 2f); // Clamping to a sensible range for brightness adjustment

            int r;
            int g;
            int b;
            if (factor <= 1f)
            {
                r = (int)MathF.Round(color.R * factor);
                g = (int)MathF.Round(color.G * factor);
                b = (int)MathF.Round(color.B * factor);
            }
            else
            {
                var brighten = factor - 1f;
                r = (int)MathF.Round(color.R + (255 - color.R) * brighten);
                g = (int)MathF.Round(color.G + (255 - color.G) * brighten);
                b = (int)MathF.Round(color.B + (255 - color.B) * brighten);
            }

            // Ensure the values are within the 0-255 range
            r = Math.Clamp(r, 0, 255);
            g = Math.Clamp(g, 0, 255);
            b = Math.Clamp(b, 0, 255);

            return Color.FromArgb(color.A, r, g, b);
        }

        /// <summary>
        /// Converts a Color object to its hexadecimal string representation.
        /// </summary>
        /// <param name="color">The Color object to convert.</param>
        /// <returns>A string representing the hexadecimal value of the color.</returns>
        public static string ToHex(this Color color)
        {
            // Format the color into hex (including alpha if needed)
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }

        /// <summary>
        /// Rolls a dice to determine success based on a given chance.
        /// </summary>
        /// <param name="chanceOfSuccess">The chance of success (0-100).</param>
        /// <returns>True if the roll is successful, otherwise false.</returns>
        public static bool RollDice(int chanceOfSuccess) => RollChance(chanceOfSuccess);

        /// <summary>
        /// Rolls a dice to determine success based on ability level. The higher the level, the higher the chance of success.
        /// </summary>
        /// <param name="abilityLevel">The level of the ability.</param>
        /// <param name="successChanceAtMaxLevel">Chance of success at maximum level (default is 100).</param>
        /// <returns>True if the roll is successful, otherwise false.</returns>
        internal static float ComputeAbilityCheckChance(int abilityLevel, int successChanceAtMaxLevel = 100)
        {
            var clampedLevel = Math.Clamp(abilityLevel, 0, WarcraftPlugin.MaxSkillLevel);
            return clampedLevel * (successChanceAtMaxLevel / (float)WarcraftPlugin.MaxSkillLevel);
        }

        public static bool RollAbilityCheck(int abilityLevel, int successChanceAtMaxLevel = 100)
        {
            return RollChance(ComputeAbilityCheckChance(abilityLevel, successChanceAtMaxLevel));
        }

        /// <summary>
        /// Rolls a dice to determine success based on ability level. The higher the level, the higher the chance of success.
        /// </summary>
        /// <param name="abilityLevel">The level of the ability.</param>
        /// <param name="maxLevelChance">Chance of success at maximum level (default is 100).</param>
        /// <returns>True if the roll is successful, otherwise false.</returns>
        [Obsolete(message: "Use RollAbilityCheck")]
        public static bool RollDice(int abilityLevel, int maxLevelChance = 100)
        {
            var chanceInterval = maxLevelChance / WarcraftPlugin.MaxSkillLevel;
            return RollDice(chanceInterval * abilityLevel);
        }

        /// <summary>
        /// Creates a box around a specified point with given dimensions.
        /// </summary>
        /// <param name="point">The center point of the box.</param>
        /// <param name="sizeX">The size of the box along the X-axis.</param>
        /// <param name="sizeY">The size of the box along the Y-axis.</param>
        /// <param name="heightZ">The height of the box along the Z-axis.</param>
        /// <returns>A Box3d object representing the created box.</returns>
        public static Box3d CreateBoxAroundPoint(Vector point, double sizeX, double sizeY, double heightZ)
        {
            return Geometry.CreateBoxAroundPoint(point, sizeX, sizeY, heightZ);
        }

        /// <summary>
        /// Creates a sphere around a specified point with given radius and segment counts.
        /// </summary>
        /// <param name="point">The center point of the sphere.</param>
        /// <param name="radius">The radius of the sphere.</param>
        /// <param name="numLatitudeSegments">The number of latitude segments (default is 10).</param>
        /// <param name="numLongitudeSegments">The number of longitude segments (default is 10).</param>
        /// <returns>A list of Vector3d objects representing the points of the sphere.</returns>
        public static List<Vector3d> CreateSphereAroundPoint(Vector point, double radius, int numLatitudeSegments = 10, int numLongitudeSegments = 10)
        {
            return Geometry.CreateSphereAroundPoint(point, radius, numLatitudeSegments, numLongitudeSegments);
        }

        /// <summary>
        /// Displays a box with specified color, duration, and width.
        /// </summary>
        /// <param name="box">The Box3d object to display.</param>
        /// <param name="color">The color of the box (default is null).</param>
        /// <param name="duration">The duration for which the box will be visible (default is 5 seconds).</param>
        /// <param name="width">The width of the box lines (default is 0.1).</param>
        public static void Show(this Box3d box, Color? color = null, float duration = 5, float width = 0.1f)
        {
            Geometry.DrawVertices(box.ComputeVertices(), color, duration, width);
        }

        /// <summary>
        /// Displays a list of points with specified color, duration, and width.
        /// </summary>
        /// <param name="points">The list of Vector3d points to display.</param>
        /// <param name="color">The color of the points (default is null).</param>
        /// <param name="duration">The duration for which the points will be visible (default is 5 seconds).</param>
        /// <param name="width">The width of the points lines (default is 0.1).</param>
        public static void Show(this List<Vector3d> points, Color? color = null, float duration = 5, float width = 0.1f)
        {
            Geometry.DrawVertices(points, color, duration, width);
        }

        /// <summary>
        /// Gets the collision box of an entity.
        /// </summary>
        /// <param name="entity">The entity to get the collision box for.</param>
        /// <returns>A Box3d object representing the collision box of the entity.</returns>
        public static Box3d CollisionBox(this CBaseModelEntity entity)
        {
            return entity.Collision.ToBox(entity.AbsOrigin);
        }

        /// <summary>
        /// Checks if a box contains a specified vector.
        /// </summary>
        /// <param name="box">The Box3d object.</param>
        /// <param name="vector">The vector to check.</param>
        /// <returns>True if the box contains the vector, otherwise false.</returns>
        public static bool Contains(this Box3d box, Vector vector)
        {
            return box.Contains(vector.ToVector3d());
        }

        /// <summary>
        /// Sends out a ray from one point to another, and optionally draws the result.
        /// </summary>
        /// <param name="origin">The starting point of the ray.</param>
        /// <param name="endOrigin">The ending point of the ray.</param>
        /// <param name="drawResult">Whether to draw the result of the ray trace.</param>
        /// <returns>Returns a Vector representing the result of the ray trace.</returns>
        public static Vector? RayTrace(Vector origin, Vector endOrigin, bool drawResult = false)
        {
            return RayTracer.Trace(origin, endOrigin, drawResult);
        }

        /// <summary>
        /// Sends out a ray from the player's position in the direction of their eye angles and optionally draws the result.
        /// </summary>
        /// <param name="player">The player controller.</param>
        /// <param name="drawResult">Whether to draw the result of the ray trace.</param>
        /// <returns>Returns a Vector representing the result of the ray trace.</returns>
        public static Vector? RayTrace(this CCSPlayerController player, bool drawResult = false)
        {
            if (player?.PlayerPawn?.Value is not { IsValid: true } pawn)
                return null;

            return RayTracer.HitPosition(RayTracer.TraceView(player.EyePosition(), pawn.GetEyeAngles(), pawn, drawResult));
        }
    }
    internal static class RandomProvider
    {
        private static readonly Random _random = Random.Shared;
#if WC_SMOKETEST
        [ThreadStatic]
        internal static double? ForcedNextDouble;
        internal static double NextDouble() => ForcedNextDouble ?? _random.NextDouble();
#else
        internal static double NextDouble() => _random.NextDouble();
#endif
        internal static int Next(int maxValue) => _random.Next(maxValue);
        internal static int Next(int minValue, int maxValue) => _random.Next(minValue, maxValue);
        internal static float NextFloat() => (float)NextDouble();
    }
}
