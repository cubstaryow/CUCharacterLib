using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CUCharacterLib
{
    internal sealed class CharacterMeterPanel
    {
        private sealed class Row
        {
            internal CharacterMedicalBar Spec;
            internal CharacterSkills.Cooldown Skill;
            internal int Seconds = -1;
            internal bool Estimate, Pending, Failed;
            internal RectTransform Root, Fill;
            internal TextMeshProUGUI Text;
            internal Image Progress;
            internal int Percent = -1;
        }

        private WoundView view;
        private string language;
        private readonly List<Row> rows = new();

        private RectTransform panel, skillsBack, timeBack;
        private const float Header = 38, Pitch = 34, Padding = 12;
        private int skillCount;
        internal void Refresh(Body body, CharacterMedicalBar[] specs, List<CharacterSkills.Cooldown> skills)
        {
            var current = WoundView.view;
            if (current == null || !current.isActiveAndEnabled || current.body != body || current.speciesText == null)
            {
                if (!ReferenceEquals(view, null)) Clear();
                return;
            }
            int available = skills != null && CharacterRuntime.IsLocalBody(body) ? skills.Count : 0;
            if (current != view || language != Locale.currentLangName || available != skillCount)
            {
                Clear();
                view = current;
                language = Locale.currentLangName;
                skillsBack = view.transform.Find("SkillsBack") as RectTransform;
                timeBack = view.transform.Find("TimeBack") as RectTransform;
                if (specs != null)
                    foreach (var spec in specs)
                        if (spec?.Fraction != null) Add(current.speciesText, spec, null);
                skillCount = available;
                for (int i = 0; i < available; i++) Add(current.speciesText, null, skills[i]);
            }
            int slot = 0;
            foreach (var row in rows)
            {
                if (row.Root == null || row.Failed) continue;
                try
                {
                    if (row.Skill != null)
                    {
                        if (UpdateSkill(body, row)) Place(row, slot++);
                        continue;
                    }
                    float value = row.Spec.Fraction(body);
                    Place(row, slot++);
                    int percent = float.IsNaN(value) ? 0 : Mathf.RoundToInt(Mathf.Clamp01(value) * 100);
                    if (percent == row.Percent) continue;
                    row.Percent = percent;
                    row.Fill.anchorMax = new Vector2(percent * .01f, 1);
                    row.Text.text = percent + "%";
                }
                catch (Exception ex)
                {
                    row.Failed = true;
                    row.Root.gameObject.SetActive(false);
                    CharacterLibPlugin.Log?.LogWarning("Medical bar disabled: " + ex.Message);
                }
            }
            if (panel == null) return;
            if (panel.gameObject.activeSelf != (slot > 0)) panel.gameObject.SetActive(slot > 0);
            if (slot > 0) Layout(slot);
        }

        // The time readout sits directly under SkillsBack. Both are siblings of our panel,
        // so hiding the original instruments does not also hide unchipped estimates.
        private void Layout(int count)
        {
            float width = 402, x = -16, y = -230;
            if (skillsBack != null)
            {
                width = skillsBack.rect.width;
                x = skillsBack.anchoredPosition.x;
                y = skillsBack.anchoredPosition.y - skillsBack.rect.height;
            }
            if (timeBack != null && timeBack.gameObject.activeInHierarchy)
                y = Mathf.Min(y, timeBack.anchoredPosition.y + timeBack.rect.yMin);
            panel.anchoredPosition = new Vector2(x, y - 8);
            panel.sizeDelta = new Vector2(width, Header + count * Pitch + 8);
        }

        private static void Place(Row row, int index)
        {
            row.Root.anchoredPosition = Vector2.down * (Header + index * Pitch) +
                (row.Spec?.Offset ?? Vector2.zero);
        }

        private static RectTransform Child(Transform parent, string name)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return rect;
        }

        private static void Paint(RectTransform rect, Color color)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            image.color = color;
        }

        private static readonly Color Ready = new(.12f, .43f, .31f);
        private static readonly Color Charging = new(.13f, .31f, .48f);
        private static readonly Color Estimate = new(.49f, .32f, .13f);

        private bool UpdateSkill(Body body, Row row)
        {
            var skill = row.Skill;
            bool visible = skill.Visible?.Invoke(body) ?? true;
            float seconds = 0;
            if (visible)
            {
                if (skill.ExternalRemaining == null) seconds = CharacterEffects.Remaining(body, skill.Key);
                else if (!CooldownSync.TryRemaining(body, skill, out seconds)) seconds = skill.ExternalRemaining(body);
            }
            visible &= !float.IsNaN(seconds) && !float.IsInfinity(seconds) && seconds >= 0;
            if (row.Root.gameObject.activeSelf != visible) row.Root.gameObject.SetActive(visible);
            if (!visible) return false;

            bool pending = false;
            if (seconds > 0 && skill.ExternalRemaining == null && !CharacterRuntime.IsAuthoritative() &&
                CharacterIdentity.TryGetActive(body, out var identity) && identity.Effects != null)
            {
                // Only the host decrements the timer. Interpolate its last snapshot without mutating it.
                seconds = Mathf.Max(0, seconds - Mathf.Max(0, Time.time - identity.Effects.ReceivedAt));
                pending = seconds <= 0;
            }
            bool unchipped = !CharacterChip.HasFunctions(body);
            var display = new CooldownDisplay(skill.Duration, seconds, unchipped, pending);
            if (row.Percent == display.Percent && row.Seconds == display.Seconds &&
                row.Estimate == display.Approximate && row.Pending == display.Pending) return true;
            row.Percent = display.Percent;
            row.Seconds = display.Seconds;
            row.Estimate = display.Approximate;
            row.Pending = display.Pending;
            row.Fill.anchorMax = new Vector2(row.Percent * .01f, 1);
            row.Progress.color = unchipped ? Estimate : row.Percent == 100 ? Ready : Charging;
            bool zh = language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
            row.Text.text = display.Caption(zh);
            return true;
        }

        private static TextMeshProUGUI Label(RectTransform parent, TextMeshProUGUI title, string text, bool right)
        {
            var rect = Child(parent, right ? "Value" : "Label");
            rect.offsetMin = new Vector2(9, 0);
            rect.offsetMax = new Vector2(-9, 0);
            var label = rect.gameObject.AddComponent<TextMeshProUGUI>();
            label.font = title.font;
            label.fontSize = 21;
            label.fontSizeMin = 14;
            label.fontSizeMax = 21;
            label.enableAutoSizing = true;
            label.enableWordWrapping = false;
            label.overflowMode = TextOverflowModes.Ellipsis;
            label.alignment = right ? TextAlignmentOptions.Right : TextAlignmentOptions.Left;
            label.raycastTarget = false;
            label.richText = false;
            label.text = text;
            return label;
        }

        private void CreatePanel(TextMeshProUGUI title)
        {
            panel = Child(view.transform, "CUCharacterLib.CharacterInfo");
            panel.anchorMin = panel.anchorMax = panel.pivot = Vector2.one;
            Paint(panel, new Color(.32f, .36f, .38f));
            var inner = Child(panel, "Background");
            inner.offsetMin = Vector2.one * 4;
            inner.offsetMax = -inner.offsetMin;
            Paint(inner, new Color(.045f, .11f, .15f));
            var heading = Child(inner, "Header");
            heading.anchorMin = Vector2.up;
            heading.pivot = new Vector2(.5f, 1);
            heading.sizeDelta = new Vector2(0, Header - 6);
            bool zh = language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
            var text = Label(heading, title, zh ? "角色信息" : "Character info", false);
            text.color = new Color(.39f, .87f, 1);
        }

        private void Add(TextMeshProUGUI title, CharacterMedicalBar spec, CharacterSkills.Cooldown skill)
        {
            if (panel == null) CreatePanel(title);
            var root = Child(panel, "Meter");
            root.anchorMin = Vector2.up;
            root.pivot = new Vector2(.5f, 1);
            root.sizeDelta = new Vector2(-2 * Padding, Pitch - 5);
            var row = new Row { Root = root, Spec = spec, Skill = skill };
            rows.Add(row);
            Paint(root, new Color(.08f, .19f, .25f));
            row.Fill = Child(root, "Fill");
            Paint(row.Fill, spec?.Color ?? Charging);
            row.Progress = row.Fill.GetComponent<Image>();
            var name = skill?.Label?.Resolve() ?? spec?.Label?.Resolve();
            var label = Label(root, title, string.IsNullOrWhiteSpace(name) ? skill?.Id ?? "" : name, false);
            label.rectTransform.anchorMax = new Vector2(.62f, 1);
            row.Text = Label(root, title, "", true);
            row.Text.rectTransform.anchorMin = new Vector2(.62f, 0);
        }

        internal void Clear()
        {
            if (panel != null)
            {
                panel.gameObject.SetActive(false);
                Object.Destroy(panel.gameObject);
            }
            panel = skillsBack = timeBack = null;
            rows.Clear();
            view = null;
        }
    }
}
