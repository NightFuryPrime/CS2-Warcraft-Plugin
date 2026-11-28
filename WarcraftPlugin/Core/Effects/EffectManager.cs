using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using WarcraftPlugin.Diagnostics;
using static CounterStrikeSharp.API.Core.Listeners;

namespace WarcraftPlugin.Core.Effects
{
    public class EffectManager : IDisposable
    {
        private readonly List<WarcraftEffect> _effects = [];
        private readonly List<WarcraftEffect> _tickScratch = [];
        private readonly List<WarcraftEffect> _destroyScratch = [];
        public static readonly float _tickRate = Server.TickInterval; // Lowest possible interval.
        private bool _initialized;
        private bool _disposed;

        internal int ActiveEffectCount => _effects.Count;

        internal void Initialize()
        {
            if (_initialized)
                return;

            WarcraftPlugin.Instance.RegisterListener<OnTick>(EffectTick);
            _initialized = true;
        }

        internal void AddEffect(WarcraftEffect effect)
        {
            if (effect == null || _disposed)
                return;

            effect.IsRemoved = false;
            _effects.Add(effect);
            using var debug = DebugTrace.Begin(effect.Owner);
            effect.DebugOperation = debug.Operation;
            var started = TryRun(effect, static e => e.OnStart(), nameof(WarcraftEffect.OnStart));
            if (debug.Includes(DebugCategory.Gameplay))
                debug.Log(DebugCategory.Gameplay, "effect.start", started ? "returned" : "failed",
                    started ? "on_start_returned" : "on_start_exception",
                    new(EntityType: effect.GetType().Name, Amount: effect.Duration));
            if (!started)
            {
                RemoveEffect(effect, finish: effect.FinishOnDestroy);
            }
        }

        internal void EffectTick()
        {
            using var measurement = WarcraftPlugin.Instance?.PerformanceDiagnostics?.Measure(PerformanceMetric.EffectTick) ?? default;
            DerivedPlayerStateManager.MaintainActiveStates();
            if (_effects.Count == 0)
                return;

            _tickScratch.Clear();
            _tickScratch.AddRange(_effects);

            for (int i = 0; i < _tickScratch.Count; i++)
            {
                var effect = _tickScratch[i];
                if (effect == null || effect.IsRemoved)
                    continue;

                if (!effect.IsOwnerActiveForTick)
                {
                    RemoveEffect(effect, finish: effect.FinishOnDestroy);
                    continue;
                }

                effect.RemainingDuration -= _tickRate;
                var elapsedTime = MathF.Max(0f, effect.Duration - MathF.Max(0f, effect.RemainingDuration));

                if (effect.TickEnabled && elapsedTime - effect.LastTick >= effect.OnTickInterval - 0.0001f)
                {
                    var prevLastTick = effect.LastTick;
                    using var resumed = DebugTrace.Resume(effect.DebugOperation);
                    if (!TryRun(effect, static e => e.OnTick(), nameof(WarcraftEffect.OnTick)))
                    {
                        RemoveEffect(effect, finish: effect.FinishOnDestroy);
                        continue;
                    }

                    // Preserve any explicit LastTick reset performed inside OnTick (e.g., cooldown/timer reset).
                    if (!effect.IsRemoved && Math.Abs(effect.LastTick - prevLastTick) < 0.00001f)
                    {
                        effect.LastTick = elapsedTime;
                    }
                }

                if (!effect.IsRemoved && effect.RemainingDuration <= 0f)
                {
                    RemoveEffect(effect, finish: true);
                }
            }

            _tickScratch.Clear();
        }

        public List<WarcraftEffect> GetEffects()
        {
            return _effects;
        }

        public List<T> GetEffectsByType<T>() where T : WarcraftEffect
        {
            return GetEffects().FindAll(x => x is T).Cast<T>().ToList();
        }

        internal void DestroyEffects(CCSPlayerController player, EffectDestroyFlags flag)
        {
            if (player == null)
                return;

            DestroyEffects(player.Handle, flag);
        }

        internal void DestroyEffects(IntPtr ownerHandle, EffectDestroyFlags flag)
        {
            if (ownerHandle == IntPtr.Zero || _effects.Count == 0)
                return;

            _destroyScratch.Clear();
            for (int i = _effects.Count - 1; i >= 0; i--)
            {
                var effect = _effects[i];
                if (effect.Owner?.Handle == ownerHandle && effect.ShouldDestroy(flag))
                {
                    _destroyScratch.Add(effect);
                }
            }

            for (int i = 0; i < _destroyScratch.Count; i++)
            {
                var effect = _destroyScratch[i];
                if (!effect.IsRemoved)
                    RemoveEffect(effect, effect.FinishOnDestroy);
            }

            _destroyScratch.Clear();
        }

        internal void DestroyEffect(WarcraftEffect effect)
        {
            if (effect == null || effect.IsRemoved)
                return;

            RemoveEffect(effect, effect.FinishOnDestroy);
        }

        internal void DestroyAllEffects(bool finishEffects = true)
        {
            if (_effects.Count == 0)
                return;

            if (!finishEffects)
            {
                for (int i = 0; i < _effects.Count; i++)
                    _effects[i].IsRemoved = true;
                _effects.Clear();
                return;
            }

            _destroyScratch.Clear();
            for (int i = _effects.Count - 1; i >= 0; i--)
                _destroyScratch.Add(_effects[i]);

            for (int i = 0; i < _destroyScratch.Count; i++)
            {
                var effect = _destroyScratch[i];
                if (!effect.IsRemoved)
                    RemoveEffect(effect, finish: true);
            }

            _destroyScratch.Clear();
        }

        private void RemoveEffect(WarcraftEffect effect, bool finish)
        {
            if (effect == null || effect.IsRemoved)
                return;

            effect.IsRemoved = true;
            _effects.Remove(effect);

            using var resumed = DebugTrace.Resume(effect.DebugOperation);
            using var debug = DebugTrace.Begin(effect.Owner);
            if (debug.Includes(DebugCategory.Gameplay))
                debug.Log(DebugCategory.Gameplay, "effect.end", "removed",
                    effect.RemainingDuration <= 0 ? "expired" : "cleanup", new(EntityType: effect.GetType().Name));
            effect.DebugOperation = default;
            if (finish)
            {
                TryRun(effect, static e => e.OnFinish(), nameof(WarcraftEffect.OnFinish));
            }
        }

        private static bool TryRun(WarcraftEffect effect, Action<WarcraftEffect> action, string operation)
        {
            try
            {
                action(effect);
                return true;
            }
            catch (Exception ex)
            {
                PersistentLogger.Error(
                    nameof(EffectManager),
                    $"{operation} failed for {effect?.GetType().Name ?? "unknown effect"}.",
                    ex);
                Console.WriteLine($"[WarcraftPlugin] {operation} failed for {effect?.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            if (_initialized)
            {
                WarcraftPlugin.Instance?.RemoveListener<OnTick>(EffectTick);
                _initialized = false;
            }

            DestroyAllEffects(finishEffects: true);
            _disposed = true;
        }
    }
}
