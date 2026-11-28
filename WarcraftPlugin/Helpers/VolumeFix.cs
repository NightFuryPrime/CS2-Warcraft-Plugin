using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using System;
using WarcraftPlugin.Diagnostics;

namespace WarcraftPlugin.Helpers
{
    internal class VolumeFix
    {
        private static bool _hooked;

        internal static void Load()
        {
            if (_hooked)
                return;

            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Unix)
                {
                    var fn = Memory.CSoundOpGameSystem_SetSoundEventParam_Linux.Value;
                    if (fn != null && fn.Handle != IntPtr.Zero)
                    {
                        fn.Hook(OnSetSoundEventParam, HookMode.Pre);
                        _hooked = true;
                    }
                    else
                    {
                        PersistentLogger.Warn(nameof(VolumeFix), "Linux SetSoundEventParam signature did not resolve; skipping hook.", mirrorConsole: false);
                    }
                }
                else
                {
                    var fn = Memory.CSoundOpGameSystem_SetSoundEventParam_Windows.Value;
                    if (fn != null && fn.Handle != IntPtr.Zero)
                    {
                        fn.Hook(OnSetSoundEventParam, HookMode.Pre);
                        _hooked = true;
                    }
                    else
                    {
                        PersistentLogger.Warn(nameof(VolumeFix), "Windows SetSoundEventParam signature did not resolve; skipping hook.", mirrorConsole: false);
                    }
                }
            }
            catch (Exception ex)
            {
                PersistentLogger.Warn(nameof(VolumeFix), $"Failed to hook SetSoundEventParam ({ex.Message}); continuing without volume fix.", mirrorConsole: false);
            }
        }

        internal static void Unload()
        {
            if (!_hooked)
                return;

            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Unix)
                {
                    var fn = Memory.CSoundOpGameSystem_SetSoundEventParam_Linux.Value;
                    if (fn != null && fn.Handle != IntPtr.Zero)
                        fn.Unhook(OnSetSoundEventParam, HookMode.Pre);
                }
                else
                {
                    var fn = Memory.CSoundOpGameSystem_SetSoundEventParam_Windows.Value;
                    if (fn != null && fn.Handle != IntPtr.Zero)
                        fn.Unhook(OnSetSoundEventParam, HookMode.Pre);
                }
            }
            catch (Exception ex)
            {
                PersistentLogger.Warn(nameof(VolumeFix), $"Failed to unhook SetSoundEventParam ({ex.Message}).", mirrorConsole: false);
            }
            finally
            {
                _hooked = false;
            }
        }

        internal static HookResult OnSetSoundEventParam(DynamicHook hook)
        {
            var hash = hook.GetParam<uint>(3);
            if (hash == 0x2D8464AF)
            {
                hook.SetParam(3, 0xBD6054E9);
            }
            return HookResult.Continue;
        }
    }
}
