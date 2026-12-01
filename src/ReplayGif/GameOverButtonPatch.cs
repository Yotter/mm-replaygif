using System;
using System.Collections.Generic;
using System.Reflection;
using Client;
using Factory;
using HarmonyLib;
using Motorways;
using Motorways.UI;
using Motorways.Views;
using UnityEngine;
using UnityEngine.UI;

namespace ReplayGif
{
    /// <summary>
    /// Adds a Replay GIF button alongside the Game Over screen's Photo Mode button, preserving
    /// its FloatingElement slide-in animation and swapping in the movie/GIF icon sprite directly
    /// from PauseScreen._movieButton at runtime (zero copied DPC assets).
    /// </summary>
    internal static class GameOverReplayButtonManager
    {
        private const string ReplayAnchorName = "ReplayGifButtonAnchor";
        private const string ReplayInactiveAnchorName = "ReplayGifButtonInactiveAnchor";
        private const string ReplayButtonRootName = "ReplayGifButton";

        private static readonly FieldInfo AppScopeField = AccessTools.Field(typeof(GameOverScreen), "_appScope")
            ?? AccessTools.Field(typeof(Screens.BaseScalingScreen), "_appScope");
        private static readonly FieldInfo ScreenStackField = AccessTools.Field(typeof(Screens.BaseScalingScreen), "_screenStack");
        private static readonly FieldInfo SoftwareCapField = AccessTools.Field(typeof(GameOverScreen), "_softwareCapabilities");
        private static readonly FieldInfo PauseMovieButtonField = AccessTools.Field(typeof(PauseScreen), "_movieButton");
        private static readonly FieldInfo TouchButtonOnClickField = AccessTools.Field(typeof(TouchButton), "_onClick");

        private static readonly Dictionary<int, ReplayButtonHandle> Handles = new Dictionary<int, ReplayButtonHandle>();
        private static Sprite _cachedMovieIconSprite;

        private sealed class ReplayButtonHandle
        {
            public GameObject VisibilityTarget;
            public GameObject ButtonRoot;
            public TouchButton Button;
            public FloatingElement Floating;
        }

        public static void EnsureButtonCreated(GameOverScreen screen)
        {
            if (screen == null || screen.photoModeButtonAnchor == null || screen.photoModeButton == null)
            {
                return;
            }

            int id = screen.GetInstanceID();
            if (Handles.TryGetValue(id, out ReplayButtonHandle existing) &&
                existing.VisibilityTarget != null &&
                existing.Button != null)
            {
                SyncVisibility(screen, screen.photoModeButtonAnchor.activeSelf);
                return;
            }

            // Check whether photoModeButton is driven by a FloatingElement whose baseElement is photoModeButtonAnchor.
            FloatingElement photoFloating = screen.photoModeButton.GetComponentInParent<FloatingElement>();
            bool buttonInsideAnchor = screen.photoModeButton.transform.IsChildOf(screen.photoModeButtonAnchor.transform);
            RectTransform photoButtonRect = screen.photoModeButton.GetComponent<RectTransform>();

            GameObject visibilityTarget;
            GameObject clonedButtonRoot;
            FloatingElement clonedFloating = null;
            TouchButton cloneButton;

            if (buttonInsideAnchor)
            {
                // Simple hierarchy: photoModeButton lives inside photoModeButtonAnchor.
                Transform anchorParent = screen.photoModeButtonAnchor.transform.parent;
                DestroyExistingChild(anchorParent, ReplayAnchorName);

                visibilityTarget = UnityEngine.Object.Instantiate(screen.photoModeButtonAnchor, anchorParent, false);
                visibilityTarget.name = ReplayAnchorName;
                PositionBeside(screen.photoModeButtonAnchor, visibilityTarget, photoButtonRect, out _);

                clonedButtonRoot = visibilityTarget;
                cloneButton = visibilityTarget.GetComponentInChildren<TouchButton>(true);
            }
            else if (photoFloating != null)
            {
                // Mini Motorways FloatingElement hierarchy:
                // photoModeButtonAnchor is the active anchor (empty RectTransform),
                // and photoFloating (holding photoModeButton) smoothly glides to it.
                Transform anchorParent = screen.photoModeButtonAnchor.transform.parent;
                DestroyExistingChild(anchorParent, ReplayAnchorName);

                GameObject clonedAnchor = UnityEngine.Object.Instantiate(screen.photoModeButtonAnchor, anchorParent, false);
                clonedAnchor.name = ReplayAnchorName;
                PositionBeside(screen.photoModeButtonAnchor, clonedAnchor, photoButtonRect, out Vector2 anchorOffsetDelta);

                GameObject clonedInactiveAnchor = null;
                if (photoFloating.UseInactiveAchorForPosition())
                {
                    GameObject srcInactive = photoFloating.InactiveAnchor;
                    Transform inactiveParent = srcInactive.transform.parent;
                    DestroyExistingChild(inactiveParent, ReplayInactiveAnchorName);
                    clonedInactiveAnchor = UnityEngine.Object.Instantiate(srcInactive, inactiveParent, false);
                    clonedInactiveAnchor.name = ReplayInactiveAnchorName;

                    if (inactiveParent == null || inactiveParent.GetComponent<LayoutGroup>() == null)
                    {
                        RectTransform srcRect = srcInactive.GetComponent<RectTransform>();
                        RectTransform dstRect = clonedInactiveAnchor.GetComponent<RectTransform>();
                        if (srcRect != null && dstRect != null)
                        {
                            dstRect.anchoredPosition = srcRect.anchoredPosition + anchorOffsetDelta;
                        }
                    }
                }

                Transform buttonParent = photoFloating.transform.parent;
                DestroyExistingChild(buttonParent, ReplayButtonRootName);

                clonedButtonRoot = UnityEngine.Object.Instantiate(photoFloating.gameObject, buttonParent, false);
                clonedButtonRoot.name = ReplayButtonRootName;
                clonedFloating = clonedButtonRoot.GetComponent<FloatingElement>();
                if (clonedFloating != null)
                {
                    clonedFloating.baseElement = clonedAnchor;
                    clonedFloating.onOptionTriggered = new FloatingElement.HiddenTrigger();
                    if (clonedInactiveAnchor != null)
                    {
                        clonedFloating.SetInactiveAnchor(clonedInactiveAnchor.transform);
                    }
                }

                cloneButton = clonedButtonRoot.GetComponentInChildren<TouchButton>(true);
                visibilityTarget = clonedAnchor;
            }
            else
            {
                // Fallback: clone photoModeButton's own GameObject directly beside it.
                Transform btnParent = screen.photoModeButton.transform.parent;
                DestroyExistingChild(btnParent, ReplayButtonRootName);

                clonedButtonRoot = UnityEngine.Object.Instantiate(screen.photoModeButton.gameObject, btnParent, false);
                clonedButtonRoot.name = ReplayButtonRootName;
                PositionBeside(screen.photoModeButton.gameObject, clonedButtonRoot, photoButtonRect, out _);

                cloneButton = clonedButtonRoot.GetComponent<TouchButton>() ?? clonedButtonRoot.GetComponentInChildren<TouchButton>(true);
                visibilityTarget = clonedButtonRoot;
            }

            if (cloneButton == null)
            {
                Plugin.Log?.LogWarning("Could not locate TouchButton on cloned ReplayGif button; aborting.");
                if (visibilityTarget != null) UnityEngine.Object.Destroy(visibilityTarget);
                if (clonedButtonRoot != null && clonedButtonRoot != visibilityTarget) UnityEngine.Object.Destroy(clonedButtonRoot);
                return;
            }

            // Replace UnityEvent cleanly so persistent Inspector listeners (OnCameraMode) are removed.
            if (TouchButtonOnClickField != null)
            {
                TouchButtonOnClickField.SetValue(cloneButton, new TouchButton.ButtonClickedEvent());
            }

            // Swap icon sprite from PauseScreen._movieButton at runtime (zero copied asset files).
            Sprite movieSprite = ResolveMovieIconSprite(screen);
            if (movieSprite != null)
            {
                ApplyIconSprite(cloneButton, movieSprite);
            }
            else
            {
                Plugin.Log?.LogWarning("Could not resolve PauseScreen._movieButton icon sprite; keeping cloned button icon.");
            }

            GameOverScreen capturedScreen = screen;
            cloneButton.AddOnClickedEvent(() => OnReplayGifButtonClicked(capturedScreen));

            // Register button & theme components on the screen so audio, input, and theme updates work natively.
            try
            {
                List<VariableDeviceSelectable> selectables = new List<VariableDeviceSelectable>();
                clonedButtonRoot.GetComponentsInChildren(true, selectables);
                if (selectables.Count > 0)
                {
                    screen.RegisterAdditionalButtons(selectables);
                }

                List<IThemeComponent> themeComponents = new List<IThemeComponent>();
                clonedButtonRoot.GetComponentsInChildren(true, themeComponents);
                if (themeComponents.Count > 0)
                {
                    screen.RegisterAdditionalThemeComponents(themeComponents);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Registering cloned button/theme components threw: {ex.Message}");
            }

            // Keep keyboard/controller navigation coherent alongside photoModeButton.
            Navigation photoNav = screen.photoModeButton.navigation;
            Navigation cloneNav = cloneButton.navigation;
            cloneNav.selectOnRight = screen.photoModeButton;
            cloneButton.navigation = cloneNav;
            photoNav.selectOnLeft = cloneButton;
            screen.photoModeButton.navigation = photoNav;

            visibilityTarget.SetActive(false);
            if (clonedFloating != null)
            {
                clonedFloating.Snap();
            }

            Handles[id] = new ReplayButtonHandle
            {
                VisibilityTarget = visibilityTarget,
                ButtonRoot = clonedButtonRoot,
                Button = cloneButton,
                Floating = clonedFloating
            };

            Plugin.Log?.LogInfo(
                $"Created GameOver ReplayGif button (floating={clonedFloating != null}, movieSprite={(movieSprite != null ? movieSprite.name : "fallback")}).");
        }

        private static void DestroyExistingChild(Transform parent, string name)
        {
            if (parent == null)
            {
                return;
            }

            Transform existing = parent.Find(name);
            if (existing != null)
            {
                UnityEngine.Object.Destroy(existing.gameObject);
            }
        }

        private static void PositionBeside(GameObject referenceObj, GameObject cloneObj, RectTransform sizeReference, out Vector2 appliedDelta)
        {
            appliedDelta = Vector2.zero;
            Transform parent = referenceObj.transform.parent;
            LayoutGroup parentLayout = parent != null ? parent.GetComponent<LayoutGroup>() : null;
            if (parentLayout != null)
            {
                int refSiblingIdx = referenceObj.transform.GetSiblingIndex();
                cloneObj.transform.SetSiblingIndex(refSiblingIdx);
                return;
            }

            RectTransform refRect = referenceObj.GetComponent<RectTransform>();
            RectTransform cloneRect = cloneObj.GetComponent<RectTransform>();
            if (refRect != null && cloneRect != null)
            {
                float btnWidth = refRect.rect.width > 1f
                    ? refRect.rect.width
                    : (sizeReference != null && sizeReference.rect.width > 1f ? sizeReference.rect.width : 90f);
                float spacing = btnWidth + 24f;
                // If anchored toward the right side of the screen, place to the left; otherwise to the right.
                float direction = refRect.anchorMax.x > 0.5f || refRect.anchoredPosition.x > 0f ? -1f : 1f;
                appliedDelta = new Vector2(spacing * direction, 0f);
                cloneRect.anchoredPosition = refRect.anchoredPosition + appliedDelta;
            }
        }

        public static void SyncVisibility(GameOverScreen screen, bool allowShow)
        {
            if (screen == null)
            {
                return;
            }

            int id = screen.GetInstanceID();
            if (!Handles.TryGetValue(id, out ReplayButtonHandle handle) ||
                handle.VisibilityTarget == null ||
                handle.Button == null)
            {
                return;
            }

            bool isTutorial = screen.GameScope != null && screen.GameScope.Get<City>()?.Rules is TutorialGameRules;
            ISoftwareCapabilities caps = SoftwareCapField?.GetValue(screen) as ISoftwareCapabilities;
            bool canShare = caps == null || caps.CanShareImage;
            bool hasRecording = RunRecorder.HasValidRecording;

            bool shouldShow = allowShow && !isTutorial && canShare && hasRecording &&
                              screen.photoModeButtonAnchor != null && screen.photoModeButtonAnchor.activeSelf;

            handle.VisibilityTarget.SetActive(shouldShow);
            if (handle.ButtonRoot != null && handle.ButtonRoot != handle.VisibilityTarget && !handle.ButtonRoot.activeSelf)
            {
                handle.ButtonRoot.SetActive(true);
            }

            handle.Button.interactable = shouldShow;
        }

        public static void HideButton(GameOverScreen screen)
        {
            if (screen == null)
            {
                return;
            }

            int id = screen.GetInstanceID();
            if (Handles.TryGetValue(id, out ReplayButtonHandle handle) && handle.VisibilityTarget != null)
            {
                handle.VisibilityTarget.SetActive(false);
            }
        }

        private static void OnReplayGifButtonClicked(GameOverScreen screen)
        {
            if (screen == null)
            {
                return;
            }

            if (!RunRecorder.HasValidRecording)
            {
                Plugin.Log?.LogWarning("ReplayGif button clicked, but no valid run recording is available.");
                return;
            }

            IScope appScope = AppScopeField?.GetValue(screen) as IScope;
            if (appScope == null)
            {
                AppRuntime runtime = UnityEngine.Object.FindObjectOfType<AppRuntime>();
                appScope = runtime?.App?.Scope;
            }

            if (appScope == null)
            {
                Plugin.Log?.LogError("Could not locate appScope to open ReplayGifEditorUI.");
                return;
            }

            ReplayGifEditorUI.Open(screen, appScope, RunRecorder.CurrentRecording);
        }

        private static Sprite ResolveMovieIconSprite(GameOverScreen screen)
        {
            if (_cachedMovieIconSprite != null)
            {
                return _cachedMovieIconSprite;
            }

            try
            {
                // First try reading directly from the "core" PauseScreen prefab asset (zero scene instantiation).
                PauseScreen pauseScreen = null;
                GameObject pausePrefab = AssetBundleUtility.LoadPrefab("core", "PauseScreen");
                if (pausePrefab != null)
                {
                    pauseScreen = pausePrefab.GetComponentInChildren<PauseScreen>(true);
                }

                if (pauseScreen == null)
                {
                    pauseScreen = UnityEngine.Object.FindObjectOfType<PauseScreen>();
                }

                if (pauseScreen == null)
                {
                    PauseScreen[] allPause = Resources.FindObjectsOfTypeAll<PauseScreen>();
                    if (allPause != null && allPause.Length > 0)
                    {
                        pauseScreen = allPause[0];
                    }
                }

                if (pauseScreen == null)
                {
                    ScreenStack stack = ScreenStackField?.GetValue(screen) as ScreenStack;
                    if (stack != null)
                    {
                        pauseScreen = stack.CreateOrRetrieveScreen<PauseScreen>(ScreenStack.MotorwaysScreen.Pause);
                    }
                }

                if (pauseScreen != null && PauseMovieButtonField != null)
                {
                    TouchButton movieBtn = PauseMovieButtonField.GetValue(pauseScreen) as TouchButton;
                    if (movieBtn != null)
                    {
                        _cachedMovieIconSprite = FindIconSpriteInButton(movieBtn);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Exception resolving PauseScreen._movieButton sprite: {ex.Message}");
            }

            return _cachedMovieIconSprite;
        }

        private static Sprite FindIconSpriteInButton(TouchButton button)
        {
            if (button == null)
            {
                return null;
            }

            Image[] images = button.GetComponentsInChildren<Image>(true);
            Image bgImage = button.image;
            Image fallback = null;

            for (int i = 0; i < images.Length; i++)
            {
                Image img = images[i];
                if (img == null || img.sprite == null)
                {
                    continue;
                }

                if (img == bgImage)
                {
                    continue;
                }

                string n = img.gameObject.name.ToLowerInvariant();
                if (n.Contains("icon") || n.Contains("glyph") || n.Contains("movie") || n.Contains("gif") || n.Contains("symbol"))
                {
                    return img.sprite;
                }

                if (fallback == null)
                {
                    fallback = img;
                }
            }

            return fallback != null ? fallback.sprite : (bgImage != null ? bgImage.sprite : null);
        }

        private static void ApplyIconSprite(TouchButton targetButton, Sprite iconSprite)
        {
            if (targetButton == null || iconSprite == null)
            {
                return;
            }

            Image[] images = targetButton.GetComponentsInChildren<Image>(true);
            Image bgImage = targetButton.image;
            Image fallback = null;

            for (int i = 0; i < images.Length; i++)
            {
                Image img = images[i];
                if (img == null || img == bgImage)
                {
                    continue;
                }

                string n = img.gameObject.name.ToLowerInvariant();
                if (n.Contains("icon") || n.Contains("glyph") || n.Contains("photo") || n.Contains("camera") || n.Contains("symbol"))
                {
                    img.sprite = iconSprite;
                    return;
                }

                if (fallback == null)
                {
                    fallback = img;
                }
            }

            if (fallback != null)
            {
                fallback.sprite = iconSprite;
            }
            else if (bgImage != null)
            {
                bgImage.sprite = iconSprite;
            }
        }
    }

    [HarmonyPatch(typeof(GameOverScreen), nameof(GameOverScreen.TransitionIn))]
    internal static class GameOverTransitionInButtonPatch
    {
        private static void Postfix(GameOverScreen __instance)
        {
            GameOverReplayButtonManager.EnsureButtonCreated(__instance);
        }
    }

    [HarmonyPatch(typeof(GameOverScreen), "EnablePhotoModeButton")]
    internal static class GameOverEnablePhotoButtonPatch
    {
        private static void Postfix(GameOverScreen __instance, ref System.Collections.IEnumerator __result)
        {
            __result = WrapCoroutine(__instance, __result);
        }

        private static System.Collections.IEnumerator WrapCoroutine(GameOverScreen screen, System.Collections.IEnumerator inner)
        {
            while (inner.MoveNext())
            {
                yield return inner.Current;
            }

            GameOverReplayButtonManager.SyncVisibility(screen, true);
        }
    }

    [HarmonyPatch(typeof(GameOverScreen), nameof(GameOverScreen.TransitionOut))]
    internal static class GameOverTransitionOutButtonPatch
    {
        private static void Postfix(GameOverScreen __instance)
        {
            GameOverReplayButtonManager.HideButton(__instance);
        }
    }
}
