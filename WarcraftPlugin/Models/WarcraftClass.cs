using System;
using System.Collections.Generic;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using System.Drawing;
using WarcraftPlugin.Helpers;
using CounterStrikeSharp.API.Modules.Utils;
using WarcraftPlugin.Core;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Localization;
using WarcraftPlugin.lang;
using WarcraftPlugin.Diagnostics;

namespace WarcraftPlugin.Models
{
    public interface IWarcraftAbility
    {
        public string InternalName { get; }
        public string DisplayName { get; }
        public string Description { get; }
    }

    public class WarcraftAbility : IWarcraftAbility
    {
        public WarcraftAbility(string displayName, string description)
        {
            DisplayName = displayName;
            Description = description;
        }

        public string InternalName => DisplayName.Replace(' ', '_').ToLowerInvariant();
        public string DisplayName { get; }
        public string Description { get; }
    }

    public class WarcraftCooldownAbility : WarcraftAbility
    {
        private readonly Func<float> _cooldownProvider;

        public float Cooldown => _cooldownProvider();

        // Constructor for dynamic cooldown
        public WarcraftCooldownAbility(string displayName, string description,
            Func<float> cooldownProvider)
            : base(displayName, description)
        {
            _cooldownProvider = cooldownProvider ?? (() => 0f);
        }

        // Constructor for static cooldown
        public WarcraftCooldownAbility(string displayName, string description,
            float cooldown)
            : this(displayName, description, () => cooldown)
        {
        }
    }


    public abstract class WarcraftClass
    {
        public string InternalName => DisplayName.Replace(' ', '_').ToLowerInvariant();
        public abstract string DisplayName { get; }
        public string LocalizedDisplayName => Localizer.Exists(InternalName) ? Localizer[InternalName] : DisplayName;
        public virtual DefaultClassModel DefaultModel { get; } = new DefaultClassModel();
        public virtual bool AppliesDefaultModel => false;
        public abstract Color DefaultColor { get; }
        public WarcraftPlayer WarcraftPlayer { get; set; }
        public CCSPlayerController Player { get; set; }

        public abstract List<IWarcraftAbility> Abilities { get; }
        private readonly Dictionary<string, GameAction> _eventHandlers = [];
        private readonly Dictionary<int, Action> _abilityHandlers = [];

        private float _killFeedIconTick;
        private KillFeedIcon? _killFeedIcon;
        private IWarcraftAbility[] _localizedAbilities;
        public abstract void Register();

        public virtual void OnPlayerSpawned() { }

        public virtual void OnPlayerDisconnected() { }

        public virtual HookResult OnTakeDamagePre(CCSPlayerPawn victimPawn, CTakeDamageInfo info) => HookResult.Continue;

        public virtual void PlayerChangingToAnotherRace()
        {
            DerivedPlayerStateManager.ResetPlayer(Player);
            if (Player?.IsValid != true || Player.PlayerPawn?.Value == null) return;

            Player.PlayerPawn.Value.SetScale(1);
            SetDefaultAppearance();
        }

        public virtual List<string> PreloadResources { get; } = [];
        public virtual List<string> WeaponWhitelist { get; } = [];
        public readonly IStringLocalizer Localizer = WarcraftPlugin.Instance?.Localizer;

        public virtual void SetDefaultAppearance()
        {
            RunWhenPawnReady(() =>
            {
                var wcPlayer = Player.GetWarcraftPlayer();
                if (wcPlayer == null)
                    return;

                var pawn = Player.PlayerPawn.Value;
                pawn.SetColor(GenerateShade(DefaultColor, wcPlayer.currentLevel));

                var model = Player.Team == CsTeam.CounterTerrorist ? DefaultModel?.CTModel : DefaultModel?.TModel;

                if (AppliesDefaultModel && !string.IsNullOrEmpty(model))
                {
                    pawn.SetModelTracked(model, Player);
                }
            });
        }

        protected void RunWhenPawnReady(Action action, int attempt = 0)
        {
            const int maxAttempts = 20;
            if (action == null || Player == null || !Player.IsValid)
                return;

            var pawn = Player.PlayerPawn?.Value;
            var ready = pawn != null && pawn.IsValid && pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance() != null;
            if (!ready)
            {
                if (attempt >= maxAttempts) return;
            using var debug = DebugTrace.Begin(Player, this);
            debug.Log(DebugCategory.Functions, "pawn.ready", "deferred", "pawn_unavailable", new(Amount: attempt + 1));
            var operation = DebugTrace.Current;
            WarcraftPlugin.Instance?.AddTimer(0.05f, () =>
            {
                using var resumed = DebugTrace.Resume(operation);
                RunWhenPawnReady(action, attempt + 1);
            }, TimerFlags.STOP_ON_MAPCHANGE);
            return;
            }

            using var readyDebug = DebugTrace.Begin(Player, this);
            readyDebug.Log(DebugCategory.Functions, "pawn.ready", "returned", "pawn_available", new(Amount: attempt));
            action();
        }

        protected bool TryGetAlivePawn(out CCSPlayerPawn pawn) => Player.TryGetAlivePawn(out pawn);

        protected bool TryGetActiveWeapon(out CBasePlayerWeapon weapon) => Player.TryGetActiveWeapon(out weapon);

        protected void SetVelocityMultiplier(string key, float multiplier)
        {
            DerivedPlayerStateManager.SetVelocityMultiplier(Player, key, multiplier);
        }

        protected void SetVelocityAdditive(string key, float additive)
        {
            DerivedPlayerStateManager.SetVelocityAdditive(Player, key, additive);
        }

        protected void SetGravityMultiplier(string key, float multiplier)
        {
            DerivedPlayerStateManager.SetGravityMultiplier(Player, key, multiplier);
        }

        protected void SetGravityAdditive(string key, float additive)
        {
            DerivedPlayerStateManager.SetGravityAdditive(Player, key, additive);
        }

        protected void SetMaxHealthBonus(string key, int bonus)
        {
            DerivedPlayerStateManager.SetMaxHealthBonus(Player, key, bonus);
        }

        protected void RemoveDerivedContribution(string key)
        {
            DerivedPlayerStateManager.RemoveContribution(Player, key);
        }

        protected void RefreshDerivedPlayerState(bool resetBaseline = false)
        {
            DerivedPlayerStateManager.RefreshDerivedPlayerState(Player, resetBaseline);
        }

        private static Color GenerateShade(Color baseColor, int shadeIndex)
        {
            if (shadeIndex < 1 || shadeIndex > 16)
            {
                return Color.White;
            }

            // Convert 1-based index to 0-based index
            int i = shadeIndex - 1;

            // Calculate the blend ratio
            double ratio = i / 15.0;

            // Interpolate between white and the base color
            int r = (int)(255 * (1 - ratio) + baseColor.R * ratio);
            int g = (int)(255 * (1 - ratio) + baseColor.G * ratio);
            int b = (int)(255 * (1 - ratio) + baseColor.B * ratio);

            // Ensure the values are within the valid range
            r = Math.Clamp(r, 0, 255);
            g = Math.Clamp(g, 0, 255);
            b = Math.Clamp(b, 0, 255);

            return Color.FromArgb(r, g, b);
        }

        public IWarcraftAbility GetAbility(int index)
        {
            var abilities = Abilities;
            if (abilities == null || index < 0 || index >= abilities.Count)
                return null;

            if (Localizer == null)
                return abilities[index];

            _localizedAbilities ??= new IWarcraftAbility[abilities.Count];
            if (index < _localizedAbilities.Length && _localizedAbilities[index] != null)
                return _localizedAbilities[index];

            var ability = abilities[index];
            var abilityNameKey = $"{InternalName}.ability.{index}";
            var abilityDescriptionKey = $"{InternalName}.ability.{index}.description";

            var localized = new WarcraftAbility(
                Localizer.Exists(abilityNameKey) ? Localizer[abilityNameKey] : ability.DisplayName,
                Localizer.Exists(abilityDescriptionKey) ? Localizer[abilityDescriptionKey] : ability.Description
            );

            if (index < _localizedAbilities.Length)
                _localizedAbilities[index] = localized;

            return localized;
        }

        protected void HookEvent<T>(Action<T> handler, HookMode hookMode = HookMode.Pre) where T : GameEvent
        {
            _eventHandlers[typeof(T).Name + (hookMode == HookMode.Pre ? "-pre" : "")] = new GameAction
            {
                EventType = typeof(T),
                Handler = (evt) =>
                {
                    if (evt is T typedEvent)
                    {
                        handler(typedEvent);
                    }
                    else
                    {
                        handler((T)evt);
                        Console.WriteLine($"Handler for event expects an event of type {typeof(T).Name}.");
                    }
                },
                HookMode = hookMode
            };
        }

        protected void HookAbility(int abilityIndex, Action handler)
        {
            _abilityHandlers[abilityIndex] = handler;
        }

        public void InvokeEvent(GameEvent @event, HookMode hookMode = HookMode.Post)
        {
            //Console.WriteLine($"Invoking event {@event.GetType().Name + (hookMode == HookMode.Pre ? "-pre" : "")}");
            if (_eventHandlers.TryGetValue(@event.GetType().Name + (hookMode == HookMode.Pre ? "-pre" : ""), out GameAction gameAction))
            {
                gameAction.Handler.Invoke(@event);
            }
        }

        internal List<GameAction> GetEventListeners()
        {
            return _eventHandlers.Values.ToList();
        }

        public bool IsAbilityReady(int abilityIndex)
        {
            return CooldownManager.IsAvailable(WarcraftPlayer, abilityIndex);
        }

        public float AbilityCooldownRemaining(int abilityIndex)
        {
            return CooldownManager.Remaining(WarcraftPlayer, abilityIndex);
        }

        public void StartCooldown(int abilityIndex, float? customCooldown = null)
        {
            var ability = Abilities[abilityIndex];

            if (ability is WarcraftCooldownAbility cooldownAbility)
            {
                CooldownManager.StartCooldown(WarcraftPlayer, abilityIndex, customCooldown ?? cooldownAbility.Cooldown);
                using var debug = DebugTrace.Begin(Player, this);
                debug.Log(DebugCategory.Abilities, "ability.cooldown", "started", "cooldown_set",
                    new(Ability: abilityIndex, Amount: customCooldown ?? cooldownAbility.Cooldown));
            }
        }

        public void InvokeAbility(int abilityIndex)
        {
            using var debug = DebugTrace.Begin(Player, this);
            if (_abilityHandlers.TryGetValue(abilityIndex, out Action value))
            {
                var started = debug.Includes(DebugCategory.Abilities) ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                debug.Log(DebugCategory.Abilities, "ability.handler", "started", "handler_registered", new(Ability: abilityIndex));
                try
                {
                    value.Invoke();
                }
                catch
                {
                    debug.Log(DebugCategory.Abilities, "ability.handler", "failed", "handler_exception", new(Ability: abilityIndex), started);
                    throw;
                }
                debug.Log(DebugCategory.Abilities, "ability.handler", "returned", "handler_finished", new(Ability: abilityIndex), started);
            }
            else
                debug.Log(DebugCategory.Abilities, "ability.handler", "rejected", "no_handler", new(Ability: abilityIndex));
        }

        public void ResetCooldowns()
        {
            CooldownManager.ResetCooldowns(WarcraftPlayer);
        }

        public void SetKillFeedIcon(KillFeedIcon? damageType)
        {
            _killFeedIconTick = Server.CurrentTime;
            _killFeedIcon = damageType;
        }

        public KillFeedIcon? GetKillFeedIcon()
        {
            return _killFeedIcon;
        }

        public void ResetKillFeedIcon()
        {
            _killFeedIcon = null;
        }

        public float GetKillFeedTick()
        {
            return _killFeedIconTick;
        }

        protected HookBinder RegisterHooks() => new(this);
        protected AbilityBinder RegisterAbilities() => new(this);

        protected readonly struct HookBinder
        {
            private readonly WarcraftClass _class;
            internal HookBinder(WarcraftClass cls) => _class = cls;

            public HookBinder Hook<T>(Action<T> handler, HookMode mode = HookMode.Post) where T : GameEvent
            {
                _class.HookEvent(handler, mode);
                return this;
            }
        }

        protected readonly struct AbilityBinder
        {
            private readonly WarcraftClass _class;
            internal AbilityBinder(WarcraftClass cls) => _class = cls;

            public AbilityBinder Bind(int abilityIndex, Action handler)
            {
                _class.HookAbility(abilityIndex, handler);
                return this;
            }
        }
    }
}
