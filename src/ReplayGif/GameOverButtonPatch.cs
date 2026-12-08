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
    /// Adds a Replay GIF button directly above the Game Over screen's Photo Mode button, preserving
    /// its FloatingElement slide-in animation and reusing the exact movie/GIF button sprites and
    /// hover states directly from PauseScreen._movieButton at runtime (zero copied DPC assets).
    /// </summary>
    internal static class GameOverReplayButtonManager
    {
        private const string ReplayAnchorName = "ReplayGifButtonAnchor";
        private const string ReplayInactiveAnchorName = "ReplayGifButtonInactiveAnchor";
        private const string ReplayButtonRootName = "ReplayGifButton";
        private const float VerticalButtonGap = 20f;

        private static readonly FieldInfo AppScopeField = AccessTools.Field(typeof(GameOverScreen), "_appScope")
            ?? AccessTools.Field(typeof(Screens.BaseScalingScreen), "_appScope");
        private static readonly FieldInfo ScreenStackField = AccessTools.Field(typeof(Screens.BaseScalingScreen), "_screenStack");
        private static readonly FieldInfo SoftwareCapField = AccessTools.Field(typeof(GameOverScreen), "_softwareCapabilities");
        private static readonly FieldInfo PauseMovieButtonField = AccessTools.Field(typeof(PauseScreen), "_movieButton");
        private static readonly FieldInfo TouchButtonOnClickField = AccessTools.Field(typeof(TouchButton), "_onClick");
        private static readonly FieldInfo TouchButtonOnSelectedField = AccessTools.Field(typeof(TouchButton), "_onSelected");
        private static readonly FieldInfo TouchButtonOnDeselectedField = AccessTools.Field(typeof(TouchButton), "_onDeselected");

        private static readonly Dictionary<int, ReplayButtonHandle> Handles = new Dictionary<int, ReplayButtonHandle>();
        private static TouchButton _cachedPauseMovieButton;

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
            RectTransform floatingRect = photoFloating != null ? photoFloating.GetComponent<RectTransform>() : null;

            GameObject visibilityTarget;
            GameObject clonedButtonRoot;
            FloatingElement clonedFloating = null;
            TouchButton cloneButton;

            if (buttonInsideAnchor)
            {
                Transform anchorParent = screen.photoModeButtonAnchor.transform.parent;
                DestroyExistingChild(anchorParent, ReplayAnchorName);

                visibilityTarget = UnityEngine.Object.Instantiate(screen.photoModeButtonAnchor, anchorParent, false);
                visibilityTarget.name = ReplayAnchorName;
                PositionAbove(screen.photoModeButtonAnchor, visibilityTarget, photoButtonRect, floatingRect, out _);

                clonedButtonRoot = visibilityTarget;
                cloneButton = visibilityTarget.GetComponentInChildren<TouchButton>(true);
            }
            else if (photoFloating != null)
            {
                Transform anchorParent = screen.photoModeButtonAnchor.transform.parent;
                DestroyExistingChild(anchorParent, ReplayAnchorName);

                GameObject clonedAnchor = UnityEngine.Object.Instantiate(screen.photoModeButtonAnchor, anchorParent, false);
                clonedAnchor.name = ReplayAnchorName;
                PositionAbove(screen.photoModeButtonAnchor, clonedAnchor, photoButtonRect, floatingRect, out Vector2 anchorOffsetDelta);

                GameObject clonedInactiveAnchor = null;
                if (photoFloating.UseInactiveAchorForPosition())
                {
                    GameObject srcInactive = photoFloating.InactiveAnchor;
                    Transform inactiveParent = srcInactive.transform.parent;
                    DestroyExistingChild(inactiveParent, ReplayInactiveAnchorName);
                    clonedInactiveAnchor = UnityEngine.Object.Instantiate(srcInactive, inactiveParent, false);
                    clonedInactiveAnchor.name = ReplayInactiveAnchorName;

                    LayoutGroup inactiveLayout = inactiveParent != null ? inactiveParent.GetComponent<LayoutGroup>() : null;
                    if (inactiveLayout is VerticalLayoutGroup)
                    {
                        clonedInactiveAnchor.transform.SetSiblingIndex(srcInactive.transform.GetSiblingIndex());
                    }
                    else
                    {
                        if (inactiveLayout != null)
                        {
                            LayoutElement le = clonedInactiveAnchor.GetComponent<LayoutElement>() ?? clonedInactiveAnchor.AddComponent<LayoutElement>();
                            le.ignoreLayout = true;
                        }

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
                Transform btnParent = screen.photoModeButton.transform.parent;
                DestroyExistingChild(btnParent, ReplayButtonRootName);

                clonedButtonRoot = UnityEngine.Object.Instantiate(screen.photoModeButton.gameObject, btnParent, false);
                clonedButtonRoot.name = ReplayButtonRootName;
                PositionAbove(screen.photoModeButton.gameObject, clonedButtonRoot, photoButtonRect, floatingRect, out _);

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

            // Replace UnityEvents cleanly so persistent Inspector listeners (OnCameraMode, etc.) are removed.
            if (TouchButtonOnClickField != null)
            {
                TouchButtonOnClickField.SetValue(cloneButton, new TouchButton.ButtonClickedEvent());
            }

            if (TouchButtonOnSelectedField != null)
            {
                TouchButtonOnSelectedField.SetValue(cloneButton, new TouchButton.ButtonClickedEvent());
            }

            if (TouchButtonOnDeselectedField != null)
            {
                TouchButtonOnDeselectedField.SetValue(cloneButton, new TouchButton.ButtonClickedEvent());
            }

            // Copy the movie/GIF icon sprite, hover/pressed SpriteState, and Animator controller
            // directly from PauseScreen._movieButton at runtime (zero copied asset files).
            TouchButton sourceMovieButton = ResolvePauseMovieButton(screen);
            string appliedSpriteName = ApplyMovieButtonVisuals(cloneButton, sourceMovieButton);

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

            // Keep keyboard/controller navigation coherent vertically (Replay button sits directly ABOVE Photo button).
            Navigation photoNav = screen.photoModeButton.navigation;
            Navigation cloneNav = cloneButton.navigation;
            cloneNav.selectOnDown = screen.photoModeButton;
            cloneButton.navigation = cloneNav;
            photoNav.selectOnUp = cloneButton;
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
                $"Created GameOver ReplayGif button above Photo button (floating={clonedFloating != null}, transition={cloneButton.transition}, sprite={appliedSpriteName}).");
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

        private static void PositionAbove(
            GameObject referenceObj,
            GameObject cloneObj,
            RectTransform photoButtonRect,
            RectTransform floatingRect,
            out Vector2 appliedDelta)
        {
            appliedDelta = Vector2.zero;
            Transform parent = referenceObj.transform.parent;
            LayoutGroup parentLayout = parent != null ? parent.GetComponent<LayoutGroup>() : null;

            if (parentLayout is VerticalLayoutGroup)
            {
                // VerticalLayoutGroup flows top-to-bottom, so placing before referenceObj puts it directly above.
                int refSiblingIdx = referenceObj.transform.GetSiblingIndex();
                cloneObj.transform.SetSiblingIndex(refSiblingIdx);
                return;
            }

            if (parentLayout != null)
            {
                // Parent is a HorizontalLayoutGroup or GridLayoutGroup — opt out of layout so we stay directly above.
                LayoutElement le = cloneObj.GetComponent<LayoutElement>() ?? cloneObj.AddComponent<LayoutElement>();
                le.ignoreLayout = true;
            }

            RectTransform refRect = referenceObj.GetComponent<RectTransform>();
            RectTransform cloneRect = cloneObj.GetComponent<RectTransform>();
            if (refRect != null && cloneRect != null)
            {
                float height = 0f;
                if (photoButtonRect != null && photoButtonRect.rect.height > 1f)
                {
                    height = photoButtonRect.rect.height;
                }
                else if (floatingRect != null && floatingRect.rect.height > 1f)
                {
                    height = floatingRect.rect.height;
                }
                else if (refRect.rect.height > 1f)
                {
                    height = refRect.rect.height;
                }
                else
                {
                    height = 84f;
                }

                float spacing = height + VerticalButtonGap;
                appliedDelta = new Vector2(0f, spacing);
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

        internal static Sprite ResolveMovieIconSprite(ScreenStack screenStack = null)
        {
            TouchButton src = ResolvePauseMovieButton(null, screenStack);
            return FindIconSpriteInButton(src);
        }

        private static TouchButton ResolvePauseMovieButton(GameOverScreen screen, ScreenStack explicitStack = null)
        {
            if (_cachedPauseMovieButton != null)
            {
                return _cachedPauseMovieButton;
            }

            try
            {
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
                    ScreenStack stack = explicitStack ?? (screen != null ? ScreenStackField?.GetValue(screen) as ScreenStack : null);
                    if (stack != null)
                    {
                        pauseScreen = stack.CreateOrRetrieveScreen<PauseScreen>(ScreenStack.MotorwaysScreen.Pause);
                    }
                }

                if (pauseScreen != null && PauseMovieButtonField != null)
                {
                    _cachedPauseMovieButton = PauseMovieButtonField.GetValue(pauseScreen) as TouchButton;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Exception resolving PauseScreen._movieButton: {ex.Message}");
            }

            return _cachedPauseMovieButton;
        }

        private static string ApplyMovieButtonVisuals(TouchButton cloneButton, TouchButton sourceMovieButton)
        {
            if (cloneButton == null || sourceMovieButton == null)
            {
                Plugin.Log?.LogWarning("Could not resolve PauseScreen._movieButton; keeping cloned button icon.");
                return "fallback";
            }

            Sprite movieIconSprite = FindIconSpriteInButton(sourceMovieButton);
            Sprite movieHoverSprite = sourceMovieButton.spriteState.highlightedSprite ?? movieIconSprite;
            Sprite moviePressedSprite = sourceMovieButton.spriteState.pressedSprite ?? movieHoverSprite;
            Sprite movieSelectedSprite = sourceMovieButton.spriteState.selectedSprite ?? movieHoverSprite;
            Sprite movieDisabledSprite = sourceMovieButton.spriteState.disabledSprite ?? movieIconSprite;

            // Identify camera icon sprites currently present on the cloned photoModeButton so we replace
            // EVERY occurrence (normal icon, hover overlay, pressed/selected SpriteState, Animator).
            Sprite origPhotoIconSprite = FindIconSpriteInButton(cloneButton);
            var origCameraSprites = new HashSet<Sprite>();
            if (origPhotoIconSprite != null) origCameraSprites.Add(origPhotoIconSprite);
            if (cloneButton.spriteState.highlightedSprite != null) origCameraSprites.Add(cloneButton.spriteState.highlightedSprite);
            if (cloneButton.spriteState.pressedSprite != null) origCameraSprites.Add(cloneButton.spriteState.pressedSprite);
            if (cloneButton.spriteState.selectedSprite != null) origCameraSprites.Add(cloneButton.spriteState.selectedSprite);
            if (cloneButton.spriteState.disabledSprite != null) origCameraSprites.Add(cloneButton.spriteState.disabledSprite);

            // 1. Replace every child Image that holds a camera icon (or icon-named image).
            bool replacedAnyImage = false;
            Image[] cloneImages = cloneButton.GetComponentsInChildren<Image>(true);
            Image bgImage = cloneButton.image;
            for (int i = 0; i < cloneImages.Length; i++)
            {
                Image img = cloneImages[i];
                if (img == null)
                {
                    continue;
                }

                string objName = img.gameObject.name.ToLowerInvariant();
                string spriteName = img.sprite != null ? img.sprite.name.ToLowerInvariant() : string.Empty;
                bool isCameraSprite = img.sprite != null &&
                                      (origCameraSprites.Contains(img.sprite) ||
                                       spriteName.Contains("photo") ||
                                       spriteName.Contains("camera"));
                bool isIconObj = img != bgImage &&
                                 (objName.Contains("icon") || objName.Contains("glyph") ||
                                  objName.Contains("photo") || objName.Contains("camera") ||
                                  objName.Contains("symbol") || objName.Contains("hover"));

                if (isCameraSprite || isIconObj)
                {
                    img.sprite = objName.Contains("hover") || objName.Contains("highlight")
                        ? movieHoverSprite
                        : movieIconSprite;
                    replacedAnyImage = true;
                }
            }

            // Fallback if no explicit icon image matched by name or sprite.
            if (!replacedAnyImage && movieIconSprite != null)
            {
                for (int i = 0; i < cloneImages.Length; i++)
                {
                    if (cloneImages[i] != null && cloneImages[i] != bgImage)
                    {
                        cloneImages[i].sprite = movieIconSprite;
                        replacedAnyImage = true;
                        break;
                    }
                }

                if (!replacedAnyImage && bgImage != null)
                {
                    bgImage.sprite = movieIconSprite;
                }
            }

            // 2. Replace Selectable.spriteState so hovering/pressing NEVER reverts to the camera sprite!
            SpriteState newState = cloneButton.spriteState;
            if (sourceMovieButton.transition == Selectable.Transition.SpriteSwap ||
                cloneButton.transition == Selectable.Transition.SpriteSwap)
            {
                newState.highlightedSprite = movieHoverSprite;
                newState.pressedSprite = moviePressedSprite;
                newState.selectedSprite = movieSelectedSprite;
                newState.disabledSprite = movieDisabledSprite;
                cloneButton.spriteState = newState;
            }
            else
            {
                // Even if ColorTint/Animation, scrub any lingering camera sprites out of spriteState.
                if (newState.highlightedSprite != null) newState.highlightedSprite = movieHoverSprite;
                if (newState.pressedSprite != null) newState.pressedSprite = moviePressedSprite;
                if (newState.selectedSprite != null) newState.selectedSprite = movieSelectedSprite;
                if (newState.disabledSprite != null) newState.disabledSprite = movieDisabledSprite;
                cloneButton.spriteState = newState;
            }

            // 3. Handle Animator if the button uses Animation transition (e.g. hover clip swapping camera sprite).
            // Note: Animator.runtimeAnimatorController setter is stripped in Mini Motorways, so if the cloned
            // button has an Animator controller different from PauseScreen._movieButton (e.g. a camera hover
            // clip), disable it and fall back cleanly to SpriteSwap/ColorTint with the GIF button's visuals.
            Animator cloneAnimator = cloneButton.GetComponent<Animator>();
            Animator sourceAnimator = sourceMovieButton.GetComponent<Animator>();
            if (cloneAnimator != null)
            {
                bool sameController = sourceAnimator != null &&
                                      cloneAnimator.runtimeAnimatorController != null &&
                                      ReferenceEquals(cloneAnimator.runtimeAnimatorController, sourceAnimator.runtimeAnimatorController);
                if (!sameController)
                {
                    cloneAnimator.enabled = false;
                    if (cloneButton.transition == Selectable.Transition.Animation)
                    {
                        cloneButton.transition = movieHoverSprite != null && movieHoverSprite != movieIconSprite
                            ? Selectable.Transition.SpriteSwap
                            : Selectable.Transition.ColorTint;
                        cloneButton.colors = sourceMovieButton.colors;
                    }
                }
            }

            // Also check child Animators (some DPC icon buttons animate an inner Icon object on hover).
            Animator[] childAnims = cloneButton.GetComponentsInChildren<Animator>(true);
            for (int i = 0; i < childAnims.Length; i++)
            {
                Animator anim = childAnims[i];
                if (anim == null || anim == cloneAnimator)
                {
                    continue;
                }

                string ctrlName = anim.runtimeAnimatorController != null
                    ? anim.runtimeAnimatorController.name.ToLowerInvariant()
                    : string.Empty;
                if (ctrlName.Contains("photo") || ctrlName.Contains("camera"))
                {
                    anim.enabled = false;
                }
            }

            Plugin.Log?.LogInfo(
                $"ReplayGif button visuals: srcTransition={sourceMovieButton.transition}, dstTransition={cloneButton.transition}, " +
                $"icon={(movieIconSprite != null ? movieIconSprite.name : "null")}, hover={(movieHoverSprite != null ? movieHoverSprite.name : "null")}, " +
                $"cloneAnim={(cloneAnimator != null && cloneAnimator.runtimeAnimatorController != null ? cloneAnimator.runtimeAnimatorController.name : "none")}(enabled={cloneAnimator != null && cloneAnimator.enabled}).");

            return movieIconSprite != null ? movieIconSprite.name : "none";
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
                if (n.Contains("icon") || n.Contains("glyph") || n.Contains("movie") ||
                    n.Contains("gif") || n.Contains("photo") || n.Contains("camera") || n.Contains("symbol"))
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
