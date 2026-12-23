using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace CUCharacterLib
{
    // 0.6.4 treats SelectCharacter's argument as a visible column. Its roster always starts
    // with vanilla indices 0..2. Translate only our own gallery calls, inside the existing
    // selection chain so Together and RaceFramework still make their own lock decisions.
    internal static class RaceFrameworkMenu
    {
        private static PreRunScript requesting;
        private static int template;
        private static bool accepted;
        private static FieldInfo initialized, bound;
        private static MethodInfo selectedRace;

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("com.casualties.raceframework", out var info) ||
                info.Instance == null || info.Metadata.Version.ToString() != "0.6.4") return;
            try
            {
                var assembly = info.Instance.GetType().Assembly;
                var menu = assembly.GetType("RaceFramework.Patches.PreRunRaceSelectPatch", true);
                var identity = assembly.GetType("RaceFramework.Core.RaceIdentityManager", true);
                var select = AccessTools.Method(menu, "SelectRosterIndex", new[] { typeof(PreRunScript), typeof(int), typeof(bool) });
                initialized = AccessTools.Field(menu, "_carouselInitialized");
                bound = AccessTools.Field(menu, "_boundPreRun");
                var getter = AccessTools.PropertyGetter(identity, "SelectedPreRunRaceId");
                if (select == null || getter == null || initialized == null || bound == null)
                    throw new MissingMemberException("RaceFramework selection hooks");
                harmony.Patch(select, new HarmonyMethod(typeof(RaceFrameworkMenu), nameof(Before)),
                    new HarmonyMethod(typeof(RaceFrameworkMenu), nameof(After)));
                selectedRace = getter;
                CharacterLibPlugin.Log?.LogInfo("Experimental RaceFramework 0.6.4 menu bridge enabled.");
            }
            catch (Exception ex) { CharacterLibPlugin.Log?.LogWarning("RaceFramework menu bridge unavailable: " + ex.Message); }
        }

        internal static bool Select(PreRunScript menu, int index)
        {
            if (selectedRace == null || !(bool)initialized.GetValue(null) || !ReferenceEquals(bound.GetValue(null), menu))
            {
                menu.SelectCharacter(index);
                return true;
            }
            requesting = menu;
            template = index;
            accepted = false;
            try
            {
                menu.SelectCharacter(index);
                return accepted && PreRunScript.characterSelected == index;
            }
            finally { requesting = null; }
        }

        private static void Before(PreRunScript __0, ref int __1)
        {
            if (requesting != null && requesting == __0) __1 = template;
        }

        private static void After(PreRunScript __0, int __1, bool __runOriginal)
        {
            if (!__runOriginal || selectedRace == null || __0 == null) return;
            try
            {
                var race = (string)selectedRace.Invoke(null, null);
                if (requesting == __0)
                    accepted = string.IsNullOrEmpty(race) && __1 == template;
                else if (!string.IsNullOrEmpty(race) || (__1 >= 0 && __1 < 3 && PreRunScript.characterSelected == __1))
                    CharacterMenu.OnRosterSelection(__0);
            }
            catch (Exception ex) { CharacterLibPlugin.Log?.LogWarning("RaceFramework selection check failed: " + ex.Message); }
        }
    }
}
