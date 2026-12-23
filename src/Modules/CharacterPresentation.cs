using System;
using CUCoreLib.Networking;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CUCharacterLib
{
    public sealed class CharacterPresentation
    {
        /// <summary>Together relays Bark events. Each peer picks a local variant, so supply one clip for exact matching.</summary>
        public AudioClip[] BarkSounds;
        public CharacterAttachment[] Attachments;
        public CharacterMedicalBar[] MedicalBars;
    }

    public sealed class CharacterAttachment
    {
        /// <summary>Defaults to body root. Resolve once at attach, e.g. b => b.limbs[0].transform.</summary>
        public Func<Body, Transform> Anchor;
        public Vector3 Offset;
        public Vector3 Scale = Vector3.one;
        public float Rotation;
        public int SortingOffset = 1;
        /// <summary>Zero-based sprite index. Negative hides both sprite and particles.</summary>
        public Func<Body, int> Stage;
        public Sprite[] Sprites;
        /// <summary>Optional particle prefab. Use a looping emitter without a destroy-on-stop action.</summary>
        public ParticleSystem Particles;
        /// <summary>Emission rate scale. Zero stops emission.</summary>
        public Func<Body, float> Emission;
    }

    public sealed class CharacterMedicalBar
    {
        public LocalizedText Label;
        public Color Color = Color.green;
        public Func<Body, float> Fraction;
        public Vector2 Offset;
    }

    internal sealed class CharacterPresentationModule : ICharacterModule
    {
        public string Id => "net.cucharacterlib.presentation";
        public CharacterAbility Create(CharacterDefinition definition, Body body)
        {
            if (MultiplayerBridge.IsRunning && MultiplayerBridge.IsServer && !MultiplayerBridge.IsHost) return null;
            var p = definition.Presentation;
            var skills = CharacterSkills.For(definition.Id);
            return p?.Attachments?.Length > 0 || p?.MedicalBars?.Length > 0 || skills?.Count > 0
                ? new Display(p ?? new CharacterPresentation(), skills) : null;
        }

        private sealed class Display : CharacterAbility, ICharacterPresentation
        {
            private readonly CharacterPresentation profile;
            private readonly List<Mount> mounts = new();
            private readonly CharacterMeterPanel meters = new();
            private readonly List<CharacterSkills.Cooldown> skills;
            internal Display(CharacterPresentation profile, List<CharacterSkills.Cooldown> skills)
            {
                this.profile = profile;
                this.skills = skills;
            }

            public override void OnAttached(Body body)
            {
                if (profile.Attachments == null) return;
                foreach (var spec in profile.Attachments)
                {
                    if (spec == null) continue;
                    var mount = new Mount(spec);
                    mounts.Add(mount);
                    try { mount.Attach(body); }
                    catch (Exception ex) { mount.Fail(ex); }
                }
            }

            public void LateTick(Body body, float deltaTime)
            {
                foreach (var mount in mounts)
                {
                    try { mount.Refresh(body); }
                    catch (Exception ex) { mount.Fail(ex); }
                }
                if (profile.MedicalBars != null || skills != null) meters.Refresh(body, profile.MedicalBars, skills);
            }

            public override void OnDetached(Body body)
            {
                meters.Clear();
                foreach (var mount in mounts) mount.Clear();
            }
        }

        private sealed class Mount
        {
            private readonly CharacterAttachment spec;
            private GameObject root;
            private SpriteRenderer sprite, parent;
            private ParticleSystem particles;
            private float rate;

            internal Mount(CharacterAttachment spec) => this.spec = spec;

            internal void Attach(Body body)
            {
                var anchor = spec.Anchor == null ? body.transform : spec.Anchor(body);
                if (anchor == null || !anchor.IsChildOf(body.transform) || anchor.GetComponentInParent<Item>() != null) return;
                parent = anchor.GetComponent<SpriteRenderer>();
                root = new GameObject("CUCharacterLib.Attachment");
                root.SetActive(false);
                root.transform.SetParent(anchor, false);
                root.transform.localPosition = spec.Offset;
                root.transform.localScale = spec.Scale;
                root.transform.localRotation = Quaternion.Euler(0, 0, spec.Rotation);
                if (spec.Sprites?.Length > 0) sprite = root.AddComponent<SpriteRenderer>();
                if (spec.Particles != null)
                {
                    particles = Object.Instantiate(spec.Particles, root.transform, false);
                    particles.gameObject.SetActive(true);
                    rate = particles.emission.rateOverTimeMultiplier;
                }
                Refresh(body);
            }

            internal void Refresh(Body body)
            {
                if (root == null) return;
                int stage = spec.Stage?.Invoke(body) ?? 0;
                bool visible = stage >= 0 && (parent == null || parent.enabled);
                if (root.activeSelf != visible) root.SetActive(visible);
                if (!visible) return;
                if (sprite != null)
                {
                    sprite.sprite = spec.Sprites[Math.Min(stage, spec.Sprites.Length - 1)];
                    sprite.sortingOrder = (parent != null ? parent.sortingOrder : 0) + spec.SortingOffset;
                    if (parent != null)
                    {
                        sprite.sortingLayerID = parent.sortingLayerID;
                        sprite.flipX = parent.flipX;
                        sprite.flipY = parent.flipY;
                    }
                }
                if (particles == null) return;
                float factor = CharacterModifiers.SafeFactor(spec.Emission?.Invoke(body) ?? 1, 0, 10);
                var emission = particles.emission;
                emission.rateOverTimeMultiplier = rate * factor;
                if (factor == 0 && particles.isPlaying) particles.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                else if (factor > 0 && !particles.isPlaying) particles.Play(true);
            }

            internal void Fail(Exception error)
            {
                Clear();
                CharacterLibPlugin.Log?.LogWarning("Attachment disabled: " + error.Message);
            }

            internal void Clear()
            {
                if (root == null) return;
                root.SetActive(false);
                Object.Destroy(root);
                root = null;
            }
        }
    }

    // Preserve native cooldown, mixer and Together's PlayerBark relay. No custom network packets.
    [HarmonyPatch(typeof(PantSound), nameof(PantSound.Bark))]
    internal static class CharacterBark
    {
        private static void Prefix(PantSound __instance, out AudioClip[] __state)
        {
            __state = null;
            if (!CharacterRuntime.TryGetDefinition(__instance.GetComponent<Body>(), out var definition)) return;
            var clips = definition.Presentation?.BarkSounds;
            if (__instance.barkSounds == null || clips == null || clips.Length == 0) return;
            foreach (var clip in clips) if (clip == null) return;
            __state = __instance.barkSounds;
            __instance.barkSounds = clips;
        }

        [HarmonyFinalizer]
        private static void Restore(PantSound __instance, AudioClip[] __state)
        {
            if (__state != null && __instance != null) __instance.barkSounds = __state;
        }
    }
}
