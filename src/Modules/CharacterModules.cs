using System;
using System.Collections.Generic;
using UnityEngine;

namespace CUCharacterLib
{
    /// <summary>Register once from a dependent BepInEx plugin's Awake. Return null for unrelated characters.</summary>
    public interface ICharacterModule
    {
        string Id { get; }
        CharacterAbility Create(CharacterDefinition definition, Body body);
    }

    /// <summary>Optional visual callback on all peers, including remote bodies.</summary>
    public interface ICharacterPresentation
    {
        void LateTick(Body body, float deltaTime);
    }

    public static class CharacterModules
    {
        private static readonly Dictionary<string, ICharacterModule> Lookup = new(StringComparer.OrdinalIgnoreCase);
        private static readonly List<ICharacterModule> Ordered = new();
        private static bool started;

        public static bool Register(ICharacterModule module)
        {
            var id = module?.Id?.Trim();
            if (started || string.IsNullOrEmpty(id) || Lookup.ContainsKey(id)) return false;
            Lookup.Add(id, module);
            Ordered.Add(module);
            return true;
        }

        public static bool TryGet<T>(string id, out T module) where T : class, ICharacterModule
        {
            module = id != null && Lookup.TryGetValue(id.Trim(), out var found) ? found as T : null;
            return module != null;
        }

        internal static IReadOnlyList<ICharacterModule> Begin()
        {
            started = true;
            return Ordered;
        }

        internal static void Reset()
        {
            started = false;
            Ordered.Clear();
            Lookup.Clear();
        }
    }

    // Optional service contracts only. Providers own native objects and release them on detach.
    public interface ICharacterLimbModule : ICharacterModule
    {
        bool TryAttach(Body body, string partId, Transform anchor, out Limb limb);
        bool TryGet(Body body, string partId, out Limb limb);
        bool Remove(Body body, string partId);
    }

    public interface ICharacterInjuryModule : ICharacterModule
    {
        bool TryGetSeverity(Body body, string partId, string injuryId, out float severity);
        bool TrySetSeverity(Body body, string partId, string injuryId, float severity);
    }

    public interface ICharacterColliderModule : ICharacterModule
    {
        bool TrySetBox(Body body, string partId, Vector2 offset, Vector2 size);
        bool Restore(Body body, string partId);
    }
}
