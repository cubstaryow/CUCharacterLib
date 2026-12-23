using HarmonyLib;
using UnityEngine;

namespace CUCharacterLib
{
    [HarmonyPatch(typeof(Body), "get_bleedClottingSpeed")]
    internal static class CharacterClotting
    {
        private static void Postfix(Body __instance, ref float __result)
        {
            __result *= CharacterModifiers.SafeFactor(CharacterModifiers.Get(__instance).ClottingSpeedMultiplier, 0, 10);
        }
    }

    [HarmonyPatch(typeof(Body), "get_canRead")]
    internal static class CharacterReading
    {
        private static void Postfix(Body __instance, ref bool __result)
        {
            var value = CharacterModifiers.Get(__instance).CanRead;
            if (value.HasValue) __result = value.Value && !__instance.mindWipe;
        }
    }

    [HarmonyPatch(typeof(Body), nameof(Body.GetTotalInsulation))]
    internal static class CharacterInsulation
    {
        private static void Postfix(Body __instance, ref float __result)
        {
            float bonus = CharacterModifiers.Get(__instance).InsulationBonus;
            if (bonus != 0 && !float.IsNaN(bonus) && !float.IsInfinity(bonus))
                __result = Mathf.Max(.5f, __result + Mathf.Clamp(bonus, -10, 10));
        }
    }
}
