using System.Collections.Generic;
using System.Reflection;
using Comfort.Common;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using TMPro;
using UnityEngine;

namespace CraftQueue.Patches
{
    public enum TaskBarCaptionMode
    {
        Auto,
        Always,
        Never,
    }
    internal class CraftQueueTaskBarButtonPatch : ModulePatch
    {
        private const string ButtonName = "CraftQueueTaskBarButton";
        private const string IconResource = "CraftQueue.task-bar-icon.png";

        private const string Caption = "CRAFT QUEUE";
        private const int CompactPaddingRight = 0;
        private const float CaptionWidthFallback = 100f;
        private const float CaptionCheckInterval = 0.1f;
        private const float CaptionSettleTime = 0.5f;
        private const float CaptionReturnMargin = 8f;
        private const float CaptionReturnDelay = 1f;
        private const int CaptionFlipLimit = 4;
        private const float CaptionFlipWindow = 10f;

        private static Texture2D iconTexture;
        private static Sprite iconSprite;
        private static bool iconUnavailable;
        private static GameObject barClone;
        private static RectTransform barTabs;
        private static UnityEngine.UI.HorizontalLayoutGroup barTabsLayout;
        private static UnityEngine.UI.HorizontalLayoutGroup barButtonLayout;
        private static TextMeshProUGUI barLabel;
        private static int fullPaddingRight;
        private static bool captionHidden;
        private static float captionExtra;
        private static float nextCaptionCheck;
        private static float captionFitsSince;
        private static TaskBarCaptionMode lastCaptionMode;
        private static int captionFlips;
        private static float captionFlipWindowStart;
        private static bool captionLatched;
        internal static void Tick()
        {
            if ((object)barClone == null)
                return;
            float now = Time.unscaledTime;
            if (now < nextCaptionCheck)
                return;
            nextCaptionCheck = now + CaptionCheckInterval;

            try
            {
                updateCaption(now);
            }
            catch (System.Exception ex)
            {
                barClone = null;
                Plugin.Instance?.LogTaskBarButtonDiagnostic("the caption check failed and is off until the menu bar is rebuilt ("
                    + ex.GetType().Name + ": " + ex.Message + ")");
            }
        }

        private static void updateCaption(float now)
        {
            if (barClone == null || barLabel == null)
            {
                barClone = null;
                return;
            }
            if (!barClone.activeInHierarchy)
            {
                captionFitsSince = -1f;
                return;
            }

            TaskBarCaptionMode mode = Plugin.Instance != null ? Plugin.Instance.TaskBarCaption : TaskBarCaptionMode.Auto;
            if (mode != lastCaptionMode)
            {
                lastCaptionMode = mode;
                captionFlips = 0;
                captionLatched = false;
                captionFitsSince = -1f;
            }

            bool hide;
            string reason;
            if (mode == TaskBarCaptionMode.Never)
            {
                hide = true;
                reason = "setting Never";
            }
            else if (mode == TaskBarCaptionMode.Always || barTabs == null || barTabsLayout == null)
            {
                hide = false;
                reason = mode == TaskBarCaptionMode.Always ? "setting Always" : "the bar's layout is unknown";
            }
            else
            {
                float available = barTabs.rect.width;
                float preferred = barTabsLayout.preferredWidth;
                if (available < 1f || preferred < 1f)
                    return;

                if (!captionHidden)
                {
                    float width = barLabel.preferredWidth;
                    if (width > 1f)
                        captionExtra = width + fullPaddingRight - CompactPaddingRight;
                    hide = preferred > available + 0.5f;
                }
                else
                {
                    bool fits = !captionLatched && preferred + captionExtra <= available - CaptionReturnMargin;
                    if (!fits)
                        captionFitsSince = -1f;
                    else if (captionFitsSince < 0f)
                        captionFitsSince = now;
                    hide = !fits || now - captionFitsSince < CaptionReturnDelay;
                }
                reason = "the entries ask for " + (captionHidden ? preferred + captionExtra : preferred).ToString("0")
                    + " px with the caption, the bar has " + available.ToString("0");

                if (hide != captionHidden)
                {
                    if (now - captionFlipWindowStart > CaptionFlipWindow)
                    {
                        captionFlipWindowStart = now;
                        captionFlips = 0;
                    }
                    if (++captionFlips > CaptionFlipLimit)
                    {
                        captionLatched = true;
                        hide = true;
                        reason = "the bar's width keeps changing, the caption stays off until the menu bar is rebuilt";
                        if (captionHidden)
                            Plugin.Instance?.LogTaskBarButtonDiagnostic("caption off: " + reason);
                    }
                }
            }

            if (hide == captionHidden)
                return;

            setCaptionHidden(hide, true);
            nextCaptionCheck = now + CaptionSettleTime;
            Plugin.Instance?.LogTaskBarButtonDiagnostic((hide ? "caption off: " : "caption on: ") + reason);
        }
        private static void evaluateNow()
        {
            if ((object)barClone == null)
                return;

            try
            {
                if (barClone == null || barTabs == null || !barClone.activeInHierarchy)
                    return;
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(barTabs);
                updateCaption(Time.unscaledTime);
            }
            catch (System.Exception ex)
            {
                Plugin.Instance?.LogTaskBarButtonDiagnostic("the caption check after a repair failed ("
                    + ex.GetType().Name + ": " + ex.Message + ")");
            }
        }

        private static void setCaptionHidden(bool hidden, bool layoutNow)
        {
            captionHidden = hidden;
            captionFitsSince = -1f;
            if (barLabel != null)
                barLabel.text = captionText();
            if (barButtonLayout != null)
            {
                barButtonLayout.padding.right = hidden ? CompactPaddingRight : fullPaddingRight;
                RectTransform rect = barButtonLayout.GetComponent<RectTransform>();
                if (rect != null)
                    UnityEngine.UI.LayoutRebuilder.MarkLayoutForRebuild(rect);
            }
            if (layoutNow && barTabs != null && barClone != null && barClone.activeInHierarchy)
                UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(barTabs);
        }
        private static string captionText()
        {
            return captionHidden ? string.Empty : Caption;
        }

        private static void registerBar(GameObject clone, Transform tabs, AnimatedToggle toggle, TextMeshProUGUI label)
        {
            barClone = null;
            if (label == null)
                return;

            barTabs = tabs.GetComponent<RectTransform>();
            barTabsLayout = tabs.GetComponent<UnityEngine.UI.HorizontalLayoutGroup>();
            barButtonLayout = toggle.GetComponent<UnityEngine.UI.HorizontalLayoutGroup>();
            barLabel = label;
            fullPaddingRight = barButtonLayout != null ? barButtonLayout.padding.right : 0;
            captionHidden = false;
            captionExtra = CaptionWidthFallback + fullPaddingRight - CompactPaddingRight;
            captionFlips = 0;
            captionLatched = false;
            captionFitsSince = -1f;
            captionFlipWindowStart = Time.unscaledTime;
            lastCaptionMode = Plugin.Instance.TaskBarCaption;
            nextCaptionCheck = 0f;
            barClone = clone;
            if (lastCaptionMode == TaskBarCaptionMode.Never)
                setCaptionHidden(true, false);
        }

        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.DeclaredMethod(typeof(MenuTaskBar), nameof(MenuTaskBar.Awake));
        }

        [PatchPostfix]
        private static void Postfix(MenuTaskBar __instance)
        {
            try
            {
                addButton(__instance);
            }
            catch (System.Exception ex)
            {
                Plugin.Instance?.LogTaskBarButtonFailure(ex);
            }
        }
        private static Texture2D loadTexture()
        {
            if (iconTexture != null)
                return iconTexture;
            if (iconUnavailable)
                return null;

            try
            {
                using (System.IO.Stream stream = typeof(CraftQueueTaskBarButtonPatch).Assembly.GetManifestResourceStream(IconResource))
                {
                    if (stream == null)
                    {
                        iconUnavailable = true;
                        return null;
                    }

                    var bytes = new byte[stream.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int step = stream.Read(bytes, read, bytes.Length - read);
                        if (step <= 0)
                            break;
                        read += step;
                    }

                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, true);
                    texture.hideFlags = HideFlags.HideAndDontSave;
                    if (!texture.LoadImage(bytes))
                    {
                        Object.Destroy(texture);
                        iconUnavailable = true;
                        return null;
                    }
                    texture.filterMode = FilterMode.Trilinear;
                    texture.wrapMode = TextureWrapMode.Clamp;
                    texture.Apply(true, false);

                    iconTexture = texture;
                    return iconTexture;
                }
            }
            catch (System.Exception ex)
            {
                iconUnavailable = true;
                Plugin.Instance?.LogTaskBarButtonDiagnostic("the menu button icon could not be loaded: " + ex.Message);
                return null;
            }
        }
        private static Sprite spriteFor(Sprite existing)
        {
            Texture2D texture = loadTexture();
            if (texture == null)
                return null;

            float pixelsPerUnit = 100f;
            if (existing != null && existing.rect.width > 0.01f && existing.pixelsPerUnit > 0.01f)
                pixelsPerUnit = texture.width * existing.pixelsPerUnit / existing.rect.width;

            if (iconSprite != null && Mathf.Abs(iconSprite.pixelsPerUnit - pixelsPerUnit) < 0.01f)
                return iconSprite;

            Sprite created = Sprite.Create(
                texture,
                new Rect(0f, 0f, texture.width, texture.height),
                new Vector2(0.5f, 0.5f),
                pixelsPerUnit);
            created.hideFlags = HideFlags.HideAndDontSave;
            iconSprite = created;
            return created;
        }
        private static void applyIcon(GameObject clone)
        {
            if (clone == null)
                return;

            foreach (UnityEngine.UI.Image image in clone.GetComponentsInChildren<UnityEngine.UI.Image>(true))
            {
                if (image == null || image.gameObject.name.IndexOf("icon", System.StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                Sprite icon = spriteFor(image.sprite);
                if (icon == null)
                {
                    image.color = new Color(0.76f, 0.68f, 0.43f, image.color.a);
                    return;
                }

                if (image.sprite != icon)
                {
                    Vector2 size = image.rectTransform.sizeDelta;
                    image.sprite = icon;
                    image.overrideSprite = null;
                    image.type = UnityEngine.UI.Image.Type.Simple;
                    image.preserveAspect = true;
                    image.rectTransform.sizeDelta = size;
                }
                image.color = new Color(1f, 1f, 1f, image.color.a);
                return;
            }
        }

        private static void unlockClone(GameObject clone)
        {
            foreach (CanvasGroup group in clone.GetComponentsInChildren<CanvasGroup>(true))
            {
                group.alpha = 1f;
                group.interactable = true;
                group.blocksRaycasts = true;
            }
        }

        private static bool isInvisible(TextMeshProUGUI label)
        {
            return !label.gameObject.activeInHierarchy
                || !label.enabled
                || label.color.a < 0.9f
                || label.canvasRenderer.GetAlpha() < 0.9f
                || (!captionHidden && label.rectTransform.rect.width < 5f)
                || label.transform.lossyScale.x < 0.01f;
        }
        private static void reportAndHeal(TextMeshProUGUI label, string stage)
        {
            bool wasHidden = isInvisible(label);
            if (wasHidden)
                Plugin.Instance.LogTaskBarButtonDiagnostic(stage
                    + ": caption was hidden (activeInHierarchy=" + label.gameObject.activeInHierarchy
                    + " enabled=" + label.enabled
                    + " colorA=" + label.color.a.ToString("0.00")
                    + " canvasA=" + label.canvasRenderer.GetAlpha().ToString("0.00")
                    + " rect=" + label.rectTransform.rect.width.ToString("0") + "x" + label.rectTransform.rect.height.ToString("0")
                    + " scale=" + label.transform.lossyScale.x.ToString("0.00") + "); restoring");

            for (Transform step = label.transform; step != null; step = step.parent)
            {
                if (!step.gameObject.activeSelf)
                    step.gameObject.SetActive(true);
                if (step.GetComponent<AnimatedToggle>() != null)
                    break;
            }
            label.enabled = true;
            if (label.color.a < 0.9f)
            {
                Color color = label.color;
                color.a = 1f;
                label.color = color;
            }
            if (label.canvasRenderer.GetAlpha() < 0.9f)
                label.canvasRenderer.SetAlpha(1f);
            if (label.text != captionText())
                label.text = captionText();
        }

        private static void addButton(MenuTaskBar taskBar)
        {
            if (Plugin.Instance == null || !Plugin.Instance.ShowTaskBarButton)
                return;
            var toggles = taskBar._toggleButtons;
            if (toggles == null || !toggles.TryGetValue(EMenuType.Hideout, out AnimatedToggle hideout) || hideout == null)
                return;
            Transform wrapper = hideout.transform;
            while (wrapper.parent != null && wrapper.parent.name != "Tabs")
                wrapper = wrapper.parent;
            if (wrapper.parent == null)
                wrapper = hideout.transform;
            Transform parent = wrapper.parent;
            if (parent == null || parent.Find(ButtonName) != null)
                return;
            GameObject clone = Object.Instantiate(wrapper.gameObject, parent);
            clone.name = ButtonName;
            clone.transform.SetSiblingIndex(wrapper.GetSiblingIndex() + 1);
            Transform clonedBadges = clone.transform.Find("NewInformation");
            if (clonedBadges != null)
                Object.Destroy(clonedBadges.gameObject);
            unlockClone(clone);
            LocalizedText localized = clone.GetComponentInChildren<LocalizedText>(true);
            TextMeshProUGUI label = localized != null
                ? localized.GetComponent<TextMeshProUGUI>()
                : clone.GetComponentInChildren<TextMeshProUGUI>(true);
            if (localized != null)
            {
                localized.enabled = false;
                Object.Destroy(localized);
            }
            if (label != null)
            {
                for (Transform step = label.transform; step != null && step != clone.transform; step = step.parent)
                    step.gameObject.SetActive(true);
                label.enabled = true;
                label.text = Caption;
                label.SetAllDirty();
            }

            applyIcon(clone);

            clone.GetComponentInChildren<HoverTooltipArea>(true)
                ?.SetMessageText("Opens the CraftQueue web interface", true);

            AnimatedToggle toggle = clone.GetComponentInChildren<AnimatedToggle>(true);
            if (toggle == null)
                return;

            registerBar(clone, parent, toggle, label);
            Plugin.Instance.RunDelayed(0.2f, () =>
            {
                if (toggle == null || label == null)
                    return;
                toggle.ToggleSilent(false);
                reportAndHeal(label, "after ToggleSilent");
                unlockClone(clone);
                applyIcon(clone);
                evaluateNow();
            });
            Plugin.Instance.RunDelayed(1.5f, () =>
            {
                if (toggle == null || label == null)
                    return;
                if (isInvisible(label))
                {
                    Animator animator = toggle.GetComponent<Animator>();
                    if (animator != null)
                        animator.enabled = false;
                    Plugin.Instance.LogTaskBarButtonDiagnostic("caption kept vanishing; animator frozen");
                }
                reportAndHeal(label, "final");
                applyIcon(clone);
                evaluateNow();
            });
            toggle.onValueChanged.AddListener(pressed =>
            {
                if (!pressed)
                    return;
                try
                {
                    Singleton<GUISounds>.Instance.PlayUISound(EUISoundType.ButtonBottomBarClick);
                }
                catch
                {
                }
                toggle.ToggleSilent(false);
                Plugin.Instance.OpenWebInterfaceFromTaskBar();
            });
        }
    }
}
