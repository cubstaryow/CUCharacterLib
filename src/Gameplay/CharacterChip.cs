using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CUCharacterLib
{
    public enum CharacterChipMode { Vanilla = 0, Disabled = 1, Custom = 2 }

    /// <summary>Personal instruments and detonation policy. Never modifies the run, endings, or another player's chip.</summary>
    public static class CharacterChip
    {
        internal const string StateKey = "cucharacterlib.chip.v1";

        /// <summary>Authority-only persistent override. Pass null to return to the character profile.</summary>
        public static bool SetMode(Body body, CharacterChipMode? mode)
        {
            if (!CharacterRuntime.IsAuthoritative() || !CharacterRuntime.TryGetId(body, out _)) return false;
            if (!mode.HasValue) return CharacterStates.Remove(body, StateKey);
            if ((uint)mode.Value > (uint)CharacterChipMode.Custom) return false;
            return CharacterStates.Set(body, StateKey, new JValue((long)mode.Value));
        }

        public static CharacterChipMode GetMode(Body body)
        {
            if (!CharacterRuntime.TryGetDefinition(body, out var definition)) return CharacterChipMode.Vanilla;
            int mode = CharacterStates.ReadChipMode(body);
            if (mode >= 0) return (CharacterChipMode)mode;
            var profile = definition.EffectiveModifiers;
            if (profile == null || profile.AllowChipSelfDestruct) return CharacterChipMode.Vanilla;
            return profile.KeepChipFunctions ? CharacterChipMode.Custom : CharacterChipMode.Disabled;
        }

        public static bool AllowSelfDestruct(Body body) => GetMode(body) == CharacterChipMode.Vanilla;

        public static bool HasFunctions(Body body) => GetMode(body) switch
        {
            CharacterChipMode.Custom => true,
            CharacterChipMode.Disabled => false,
            _ => WorldGeneration.world != null && !WorldGeneration.unchipped
        };

        private static bool LocalUnchipped() => !HasFunctions(PlayerCamera.main?.body);
        private static bool QuitWithoutExplosion() => WorldGeneration.unchipped || !AllowSelfDestruct(PlayerCamera.main?.body);
        private static bool StartAllowed(PlayerCamera __instance) => AllowSelfDestruct(__instance.body);
        private static bool RequestAllowed() => AllowSelfDestruct(PlayerCamera.main?.body);

        // Recheck after each wait. A new body must never inherit the old body's countdown.
        private static IEnumerator Guard(IEnumerator original, Body body, PlayerCamera camera)
        {
            try
            {
                while (body != null && AllowSelfDestruct(body) && (camera == null || camera.body == body))
                {
                    if (!original.MoveNext()) yield break;
                    yield return original.Current;
                }
                if (camera != null) camera.selfDestructActive = false;
            }
            finally { (original as IDisposable)?.Dispose(); }
        }

        private static void GuardLocal(PlayerCamera __instance, ref IEnumerator __result)
        {
            if (__result != null) __result = Guard(__result, __instance.body, __instance);
        }

        private static PropertyInfo netBody;
        private static void GuardServer(object __0, ref IEnumerator __result)
        {
            if (__result == null || __0 == null) return;
            var body = netBody.GetValue(__0) as Body;
            if (body != null) __result = Guard(__result, body, null);
        }

        private static PlayerCamera hud;
        private static WoundView hudView;
        private static bool? lastHidden;

        // Keep SetUnchippedUI's argument and its separate depth-meter test in sync.
        private static void PersonalHud(PlayerCamera __instance, ref bool __0)
        {
            if (__instance != PlayerCamera.main || GetMode(__instance.body) == CharacterChipMode.Vanilla) return;
            __0 = !HasFunctions(__instance.body);
        }

        internal static void RefreshHud()
        {
            var camera = PlayerCamera.main;
            var view = WoundView.view;
            if (camera == null || view == null || WorldGeneration.world == null)
            {
                lastHidden = null;
                hud = null;
                hudView = null;
                return;
            }
            if (camera.body == null || view.disableWhenUnchipped == null ||
                camera.depthMeter == null) return;
            bool custom = GetMode(camera.body) != CharacterChipMode.Vanilla;
            if (!custom && !lastHidden.HasValue) return;
            bool hidden = custom ? !HasFunctions(camera.body) : WorldGeneration.unchipped;
            if (custom && hud == camera && hudView == view && lastHidden == hidden) return;
            camera.SetUnchippedUI(hidden);
            hud = camera;
            hudView = view;
            lastHidden = custom ? hidden : null;
        }

        internal static void RestoreHud()
        {
            if (lastHidden.HasValue && hud != null && hud == PlayerCamera.main && WoundView.view != null &&
                WorldGeneration.world != null && hud.depthMeter != null) hud.SetUnchippedUI(WorldGeneration.unchipped);
            hud = null;
            hudView = null;
            lastHidden = null;
        }

        // Replace only presentation reads, never the global getter used by MPfix, saves and world logic.
        private static IEnumerable<CodeInstruction> HudReads(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var getter = AccessTools.PropertyGetter(typeof(WorldGeneration), nameof(WorldGeneration.unchipped));
            var replacement = AccessTools.Method(typeof(CharacterChip),
                original.DeclaringType == typeof(PauseHandler) ? nameof(QuitWithoutExplosion) : nameof(LocalUnchipped));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getter)) instruction.operand = replacement;
                yield return instruction;
            }
        }

        internal static void Install(Harmony harmony)
        {
            HarmonyMethod Hook(string name) => name == null ? null : new HarmonyMethod(typeof(CharacterChip), name);
            void Patch(Type type, string method, string before = null, string after = null, string rewrite = null)
            {
                try
                {
                    var target = AccessTools.Method(type, method) ?? throw new MissingMethodException(type.Name, method);
                    harmony.Patch(target, Hook(before), Hook(after), Hook(rewrite));
                }
                catch (Exception ex) { CharacterLibPlugin.Log?.LogWarning("Chip hook " + method + " failed: " + ex.Message); }
            }

            Patch(typeof(PlayerCamera), "StartSelfDestruct", nameof(StartAllowed));
            Patch(typeof(PlayerCamera), "SelfDestructSequence", after: nameof(GuardLocal));
            var together = AccessTools.TypeByName("Together.PlayerCamera_StartSelfDestruct_MultiplayerPatch");
            if (together != null)
            {
                // Together's postfix still runs when a Harmony prefix skips the original.
                Patch(together, "ClientRequestSuicide", nameof(RequestAllowed));
                var sequence = AccessTools.Method(together, "SelfDestructSequence");
                if (sequence?.GetParameters().Length == 1)
                    netBody = AccessTools.Property(sequence.GetParameters()[0].ParameterType, "body");
                if (netBody?.PropertyType == typeof(Body))
                    Patch(together, "SelfDestructSequence", after: nameof(GuardServer));
                else CharacterLibPlugin.Log?.LogWarning("Together chip guard: NetBody.body not found.");
            }
            Patch(typeof(PauseHandler), "TryQuit", rewrite: nameof(HudReads));
            Patch(typeof(PlayerCamera), "SetUnchippedUI", nameof(PersonalHud), rewrite: nameof(HudReads));
            foreach (var name in new[] { "HandleWoundView", "HandleUnconsciousScreen", "HandleScreenShaders",
                "HandleHealthPanelButtonSprite", "HandleGunMenu" })
                Patch(typeof(PlayerCamera), name, rewrite: nameof(HudReads));
            Patch(typeof(WoundView), "UpdateView", rewrite: nameof(HudReads));
            Patch(typeof(WoundView), "Update", rewrite: nameof(HudReads));
            Patch(typeof(MoodleManager), "AddMoodle", rewrite: nameof(HudReads));
            Patch(typeof(MoodleManager), "AddAllMoodles", rewrite: nameof(HudReads));
            Patch(typeof(DislocationMinigame), "Update", rewrite: nameof(HudReads));
        }
    }
}
