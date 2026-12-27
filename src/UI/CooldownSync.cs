using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CUCharacterLib
{
    // Display data only. An extension may calculate remaining time against the
    // host's cumulative world clock, which need not agree with the client's.
    internal static class CooldownSync
    {
        private sealed class Sample
        {
            internal readonly Dictionary<CharacterSkills.Cooldown, float> Seconds = new();
            internal double ReceivedAt;
        }

        private static ConditionalWeakTable<Body, Sample> samples = new();
        [ThreadStatic] private static bool sampling;

        internal static void Clear(Body body) => samples.Remove(body);
        internal static void Reset() => samples = new();

        internal static void Attach(Body body, string characterId, JObject packet)
        {
            var skills = CharacterSkills.For(characterId);
            if (skills == null || sampling) return;
            JObject seconds = null;
            sampling = true;
            try
            {
                for (int i = 0, count = skills.Count; i < count && i < skills.Count; i++)
                {
                    var skill = skills[i];
                    if (skill.ExternalRemaining == null) continue;
                    try
                    {
                        float value = skill.ExternalRemaining(body);
                        if (value >= 0 && !float.IsInfinity(value))
                            (seconds ??= new JObject())[skill.Key] = value;
                    }
                    catch (Exception)
                    {
                        // Some extensions can only read a local player. An optional
                        // HUD callback must never prevent delivery of character state.
                    }
                }
            }
            finally { sampling = false; }
            if (seconds != null) packet["cooldowns"] = seconds;
        }

        internal static void Receive(Body body, string characterId, JObject packet)
        {
            // Only trust values for local registrations. Missing metadata means
            // the host uses an older library or could not read this timer.
            if (packet["cooldowns"] is not JObject seconds || CharacterSkills.For(characterId) is not { } skills)
            {
                Clear(body);
                return;
            }
            var sample = samples.GetValue(body, _ => new Sample());
            sample.Seconds.Clear();
            sample.ReceivedAt = Time.timeAsDouble;
            foreach (var skill in skills)
            {
                if (skill.ExternalRemaining == null) continue;
                var token = seconds[skill.Key];
                if (token?.Type != JTokenType.Float && token?.Type != JTokenType.Integer) continue;
                // Only ordinary JSON numbers are expected. Oversized integers
                // must not throw and prevent the gameplay state from applying.
                if (((JValue)token).Value is not IConvertible number) continue;
                double value = number.ToDouble(System.Globalization.CultureInfo.InvariantCulture);
                if (value >= 0 && value <= float.MaxValue) sample.Seconds[skill] = (float)value;
            }
        }

        internal static bool TryRemaining(Body body, CharacterSkills.Cooldown skill, out float remaining)
        {
            remaining = 0;
            if (CharacterRuntime.IsAuthoritative() || !samples.TryGetValue(body, out var sample)
                || !sample.Seconds.TryGetValue(skill, out float seconds)) return false;
            double elapsed = Math.Max(0, Time.timeAsDouble - sample.ReceivedAt);
            remaining = (float)Math.Max(0, seconds - elapsed);
            return true;
        }
    }
}
