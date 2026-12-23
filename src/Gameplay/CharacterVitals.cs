using UnityEngine;

namespace CUCharacterLib
{
    public static class CharacterVitals
    {
        public static float CapacityLiters(Body body) => body == null ? 0 : 5f * body.bloodScale;
        public static float BloodLiters(Body body) => body == null ? 0 : body.bloodToLitersBody(body.bloodVolume) * body.bloodScale;

        private static float CapacityScale(CharacterModifierProfile profile)
        {
            float liters = profile?.BloodCapacityLiters ?? 0;
            return liters > 0 && !float.IsInfinity(liters) ? Mathf.Clamp(liters, .5f, 50f) / 5f : 0f;
        }

        internal static float LossFactor(CharacterModifierProfile profile, float factor)
        {
            float scale = CapacityScale(profile);
            return Mathf.Min(10f, CharacterModifiers.SafeFactor(factor, 0, 10) / (scale > 0 ? scale : 1f));
        }

        private static void Override(ref bool field, ref bool? original, bool? value)
        {
            if (value.HasValue)
            {
                original ??= field;
                field = value.Value;
            }
            else if (original.HasValue)
            {
                field = original.Value;
                original = null;
            }
        }

        internal static void Apply(Body body, CharacterIdentity identity, CharacterModifierProfile profile)
        {
            Override(ref body.hasFur, ref identity.OriginalFur, profile?.HasFur);
            Override(ref body.hasGills, ref identity.OriginalGills, profile?.HasGills);
            float scale = CapacityScale(profile);
            if (scale > 0)
            {
                if (!identity.OriginalBloodScale.HasValue) identity.OriginalBloodScale = body.bloodScale;
                body.bloodScale = scale;
            }
            else if (identity.OriginalBloodScale.HasValue)
            {
                body.bloodScale = identity.OriginalBloodScale.Value;
                identity.OriginalBloodScale = null;
            }
        }
    }
}
