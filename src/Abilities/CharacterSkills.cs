using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace CUCharacterLib
{
    /// <summary>Self-cast actions. Gameplay code runs only on the authority and receives no client-supplied target.</summary>
    public static class CharacterSkills
    {
        private static string Key(string id) => "cucharacterlib.skill." + id.Trim().ToLowerInvariant();

        internal sealed class Cooldown
        {
            internal string Key, Id;
            internal LocalizedText Label;
            internal float Duration;
            internal Func<Body, bool> Visible;
            internal Func<Body, float> ExternalRemaining;
        }

        private static readonly Dictionary<string, List<Cooldown>> Bars = new(StringComparer.OrdinalIgnoreCase);

        internal static List<Cooldown> For(string characterId) =>
            Bars.TryGetValue(characterId, out var skills) ? skills : null;

        /// <summary>Override the label and optional learned/equipped predicate. Never calls canUse for display.</summary>
        public static bool ConfigureBar(string characterId, string skillId, LocalizedText label, Func<Body, bool> visible = null)
        {
            if (string.IsNullOrWhiteSpace(characterId) || string.IsNullOrWhiteSpace(skillId)) return false;
            var entry = For(characterId.Trim())?.Find(x => x.Key == Key(skillId));
            if (entry == null) return false;
            entry.Label = label;
            entry.Visible = visible;
            return true;
        }

        /// <summary>For active skills outside CharacterSkills. Supply read-only remaining simulation seconds.</summary>
        public static bool RegisterCooldownBar(string characterId, string skillId, float duration,
            Func<Body, float> remaining, LocalizedText label = null, Func<Body, bool> visible = null)
        {
            if (remaining == null || string.IsNullOrWhiteSpace(characterId) || string.IsNullOrWhiteSpace(skillId) ||
                !(duration > 0) || float.IsInfinity(duration)) return false;
            var id = characterId.Trim();
            if (For(id)?.Exists(x => x.Key == Key(skillId)) == true) return false;
            AddBar(id, new Cooldown { Key = Key(skillId), Id = skillId.Trim(), Duration = duration,
                ExternalRemaining = remaining, Label = label, Visible = visible });
            return true;
        }

        private static void AddBar(string id, Cooldown entry)
        {
            if (!Bars.TryGetValue(id, out var list)) Bars[id] = list = new List<Cooldown>();
            list.RemoveAll(x => x.Key == entry.Key);
            list.Add(entry);
        }

        internal static void RemoveBar(string characterId, string operation) =>
            For(characterId)?.RemoveAll(x => x.ExternalRemaining == null &&
                string.Equals(x.Key, operation, StringComparison.OrdinalIgnoreCase));

        public static bool Register(string characterId, string skillId, float cooldownSeconds,
            Func<Body, bool> execute, float staminaCost = 0, Func<Body, bool> canUse = null)
        {
            if (string.IsNullOrWhiteSpace(characterId) || string.IsNullOrWhiteSpace(skillId) || execute == null ||
                !(cooldownSeconds > 0) || float.IsInfinity(cooldownSeconds) || !(staminaCost >= 0) ||
                float.IsInfinity(staminaCost)) return false;
            characterId = characterId.Trim();
            string key = Key(skillId);
            foreach (var op in CharacterAuthority.GetOperations(characterId))
                if (string.Equals(key, op, StringComparison.OrdinalIgnoreCase)) return false;
            var timer = new CharacterEffect { Id = key, Attribute = CharacterEffects.Timer,
                Duration = cooldownSeconds, Stacking = EffectStacking.Independent };
            bool registered = CharacterAuthority.RegisterHandler(characterId, key, (body, data) =>
            {
                if (!CharacterRuntime.IsAuthoritative() || !CharacterRuntime.IsBodySyncReady(body) ||
                    !CharacterRuntime.TryGetInstanceId(body, out var instance) || data.Value<string>("instance") != instance)
                    return CharacterAuthority.Fail("identity");
                if (!body.alive || !body.conscious || body.sleeping) return CharacterAuthority.Fail("unavailable");
                if (CharacterEffects.Remaining(body, key) > 0) return CharacterAuthority.Fail("cooldown");
                if (!(body.stamina >= staminaCost)) return CharacterAuthority.Fail("stamina");
                if (canUse != null && !canUse(body)) return CharacterAuthority.Fail("condition");
                // Reserve before invoking user code so even a nested request cannot cast twice.
                if (!CharacterEffects.Apply(body, timer)) return CharacterAuthority.Fail("effect-limit");
                float before = body.stamina;
                body.stamina -= staminaCost;
                bool success = false;
                try
                {
                    success = execute(body);
                    return success ? CharacterAuthority.Ok() : CharacterAuthority.Fail("rejected");
                }
                finally
                {
                    if (!success && body != null && CharacterRuntime.TryGetInstanceId(body, out var current) && instance == current)
                    {
                        body.stamina = before;
                        CharacterEffects.Remove(body, key);
                    }
                }
            });
            if (registered) AddBar(characterId, new Cooldown { Id = skillId.Trim(), Key = key, Duration = cooldownSeconds });
            return registered;
        }

        public static bool Request(string characterId, string skillId, Action<JObject> onReply = null)
        {
            if (string.IsNullOrWhiteSpace(skillId) || !CharacterRuntime.TryGetLocalBody(out var body) ||
                !CharacterRuntime.Is(body, characterId) || !CharacterRuntime.TryGetInstanceId(body, out var instance)) return false;
            return CharacterAuthority.Request(characterId, Key(skillId), new JObject { ["instance"] = instance }, onReply);
        }

        public static bool IsCoolingDown(Body body, string skillId) =>
            !string.IsNullOrWhiteSpace(skillId) && CharacterEffects.Remaining(body, Key(skillId)) > 0;
    }
}
