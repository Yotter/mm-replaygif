using System;
using System.Collections.Generic;
using System.Reflection;
using Client;
using Factory;
using HarmonyLib;
using Motorways;
using Motorways.Constants;
using Motorways.Themes;
using Motorways.UI;
using Motorways.Views;
using Popups;
using Screens;
using UnityEngine;
using UnityEngine.UI;
using Utils;

namespace ReplayGif
{
    /// <summary>
    /// Native Photo-Mode-style Replay GIF screen controller.
    /// Reuses Mini Motorways' live PhotoScreen (transition animations, sharp unblurred city view,
    /// left-side Pins &amp; Text Overlay toggles, and Back button) while removing the Frame option
    /// (centering the remaining 2 options), swapping the right-side shutter icon for the native
    /// GIF icon (SPR_GifUI_Gif), playing the real simulated city live in the background during
    /// encoding with vanilla MovieScreen's loading animation, auto-saving to Pictures/Mini Motorways,
    /// and showing vanilla MovieScreen's confirmation popup.
    /// </summary>
    public sealed class ReplayGifEditorUI : MonoBehaviour
    {
        // OverlayBaseScreen fields
        private static readonly FieldInfo PinButtonAnchorField = AccessTools.Field(typeof(OverlayBaseScreen), "_pinButtonAnchor");
        private static readonly FieldInfo TitleButtonAnchorField = AccessTools.Field(typeof(OverlayBaseScreen), "_titleButtonAnchor");
        private static readonly FieldInfo FrameButtonAnchorField = AccessTools.Field(typeof(OverlayBaseScreen), "_frameButtonAnchor");
        private static readonly FieldInfo PinToggleButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_pinToggleButton");
        private static readonly FieldInfo TitleOptionButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_titleOptionButton");
        private static readonly FieldInfo FrameOptionButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_frameOptionButton");
        private static readonly FieldInfo TakePhotoButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_takePhotoButton");
        private static readonly FieldInfo CameraFramingGroupField = AccessTools.Field(typeof(OverlayBaseScreen), "_cameraFramingCanvasGroup");
        private static readonly FieldInfo NonPhotoLayerField = AccessTools.Field(typeof(OverlayBaseScreen), "_nonPhotoLayer");
        private static readonly FieldInfo FrameCanvasGroupField = AccessTools.Field(typeof(OverlayBaseScreen), "_frameCanvasGroup");
        private static readonly FieldInfo CityTitleField = AccessTools.Field(typeof(OverlayBaseScreen), "_cityTitle");
        private static readonly FieldInfo ScoreTitleField = AccessTools.Field(typeof(OverlayBaseScreen), "_scoreTitle");
        private static readonly FieldInfo WeekTitleField = AccessTools.Field(typeof(OverlayBaseScreen), "_weekTitle");
        private static readonly FieldInfo ChallengeTitleTextField = AccessTools.Field(typeof(OverlayBaseScreen), "_challengeTitleText");
        private static readonly FieldInfo ChallengeIconContainerField = AccessTools.Field(typeof(OverlayBaseScreen), "_challengeIconContainer");
        private static readonly FieldInfo ChallengeButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_challengeButton");
        private static readonly FieldInfo EndlessOptionButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_endlessOptionButton");
        private static readonly FieldInfo ExpertOptionButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_expertOptionButton");
        private static readonly FieldInfo CreativeOptionButtonField = AccessTools.Field(typeof(OverlayBaseScreen), "_creativeOptionButton");

        // PhotoScreen & BaseScalingScreen fields
        private static readonly FieldInfo PhotoFlashField = AccessTools.Field(typeof(PhotoScreen), "_flash");
        private static readonly FieldInfo PhotoCopyMaterialField = AccessTools.Field(typeof(PhotoScreen), "_photoModeCopyMaterial");
        private static readonly FieldInfo PhotoFolderStringField = AccessTools.Field(typeof(PhotoScreen), "_folderString");
        private static readonly FieldInfo ScreenCanvasField = AccessTools.Field(typeof(BaseScalingScreen), "_canvas");
        private static readonly FieldInfo ScreenPopupStackField = AccessTools.Field(typeof(BaseScalingScreen), "popupStack");

        // GameCamera & MovieScreen fields
        private static readonly FieldInfo GameCameraOverlayField = AccessTools.Field(typeof(GameCamera), "_overlayCamera");
        private static readonly FieldInfo MoviePlayAnimatorField = AccessTools.Field(typeof(MovieScreen), "_playButtonAnimator");
        private static readonly FieldInfo MovieLoadingSpriteField = AccessTools.Field(typeof(MovieScreen), "_loadingSprite");

        private static readonly int LoadingAnimatorBool = Animator.StringToHash("Loading");

        public static ReplayGifEditorUI ActiveInstance { get; private set; }

        // Test hooks (used by TestHarness automated UI verification).
        internal bool IsGenerating => _isGenerating;
        internal bool IsAttached => _photoScreen != null;
        internal PhotoScreen AttachedPhotoScreen => _photoScreen;
        internal ReplayRenderResult LastRenderResult => _lastRenderResult;
        internal bool LastSaveTriggeredPopup => _lastSaveTriggeredPopup;
        internal bool TestSkipDiskSave { get; set; }
        internal int? TestOverrideMaxDim { get; set; }

        private IScope _appScope;
        private IScope _gameScope;
        private ScreenStack _screenStack;
        private RunRecording _recording;
        private PhotoScreen _photoScreen;
        private GameObject _cachedCityPrefab;

        private bool _attached;
        private bool _isGenerating;
        private bool _cancelRequested;
        private bool _popBackAfterCancel;
        private float _savedCameraFramerAlpha = 1f;
        private Coroutine _renderCoroutine;
        private ReplayRenderResult _lastRenderResult;
        private bool _lastSaveTriggeredPopup;

        // Cached references & saved vanilla PhotoScreen state for lossless restoration on exit.
        private GameObject _frameButtonAnchor;
        private GameObject _frameInactiveAnchor;
        private GameObject _frameButtonObject;
        private RectTransform _activeToolbarLayoutRect;
        private RectTransform _inactiveToolbarLayoutRect;
        private TouchButton _titleTouchButton;
        private Navigation _savedTitleNav;
        private bool _hasSavedTitleNav;
        private TouchButton _takePhotoButton;
        private Image _symbolImage;
        private Image _highlightSymbolImage;
        private Sprite _savedSymbolSprite;
        private Sprite _savedHighlightSymbolSprite;
        private bool _savedSymbolPreserveAspect;
        private bool _savedHighlightPreserveAspect;
        private GameObject _loadingSpinnerObj;
        private Image _loadingSpinnerImage;
        private Animator _loadingSpinnerAnimator;

        public static bool IsControlling(OverlayBaseScreen screen)
        {
            return ActiveInstance != null &&
                   screen != null &&
                   ReferenceEquals(ActiveInstance._photoScreen, screen);
        }

        public static void Open(GameOverScreen gameOverScreen, IScope appScope, RunRecording recording)
        {
            if (ActiveInstance != null)
            {
                return;
            }

            if (gameOverScreen == null || appScope == null || recording == null || !recording.HasValidReplayData)
            {
                return;
            }

            IScope gameScope = gameOverScreen.GameScope;
            ScreenStack screenStack = appScope.Get<ScreenStack>();
            if (gameScope == null || screenStack == null)
            {
                Plugin.Log?.LogError("ReplayGifEditorUI.Open failed: missing gameScope or screenStack.");
                return;
            }

            var hostObj = new GameObject("ReplayGifPhotoModeController");
            DontDestroyOnLoad(hostObj);
            var controller = hostObj.AddComponent<ReplayGifEditorUI>();
            ActiveInstance = controller;

            controller._appScope = appScope;
            controller._gameScope = gameScope;
            controller._screenStack = screenStack;
            controller._recording = recording;

            // Push Mini Motorways' native PhotoScreen so the exact Photo Mode background-fade
            // and city-comes-into-view transition plays automatically.
            screenStack.PushScreen(ScreenStack.MotorwaysScreen.Photo, false, gameScope, true);
        }

        public static void CloseIfOpen()
        {
            if (ActiveInstance != null)
            {
                ActiveInstance.ForceShutdown();
            }
        }

        internal bool TryAttachOnTransitionIn(PhotoScreen photoScreen)
        {
            if (photoScreen == null)
            {
                return false;
            }

            if (_attached && ReferenceEquals(_photoScreen, photoScreen))
            {
                ApplyReplayPhotoLayout();
                return true;
            }

            if (_attached)
            {
                return false;
            }

            _photoScreen = photoScreen;
            _attached = true;

            CachePhotoScreenReferences();
            ApplyReplayPhotoLayout();
            ApplyGifActionButtonVisuals();
            CreateLoadingSpinnerInsideActionButton();

            // Always start with no decorative frame in Replay GIF mode.
            DisableAllDecorativeFrames();

            // Snap floating toolbar buttons after updating inactive anchor layout so they slide
            // straight horizontally into their centered positions with zero diagonal drift.
            SnapOptionFloatingElements();

            Plugin.Log?.LogInfo("ReplayGif attached to native PhotoScreen (2-option centered layout, GIF action button ready).");
            return true;
        }

        internal void OnToolbarVisibilityUpdated()
        {
            if (!_attached || _photoScreen == null)
            {
                return;
            }

            ApplyReplayPhotoLayout();

            if (_isGenerating)
            {
                SetGeneratingUiState(true);
            }
        }

        internal void OnCreateGifPressed()
        {
            if (!_attached || _photoScreen == null || _isGenerating)
            {
                return;
            }

            if (_recording == null || !_recording.HasValidReplayData)
            {
                Plugin.Log?.LogWarning("ReplayGif create button clicked without valid recording.");
                return;
            }

            _isGenerating = true;
            _cancelRequested = false;
            _popBackAfterCancel = false;
            _lastRenderResult = null;
            _lastSaveTriggeredPopup = false;

            SetGeneratingUiState(true);

            TouchToggle pinToggle = PinToggleButtonField?.GetValue(_photoScreen) as TouchToggle;
            bool showPins = pinToggle != null && pinToggle.IsOn;

            var options = new ReplayRenderOptions
            {
                SpeedPreset = ReplaySpeedPreset.Fast200x,
                PipMode = showPins ? ReplayPipMode.All : ReplayPipMode.None,
                MaxCaptureDimension = TestOverrideMaxDim ?? 960
            };

            Material photoCopyMat = PhotoCopyMaterialField?.GetValue(_photoScreen) as Material;

            _renderCoroutine = StartCoroutine(ReplayEngine.RenderReplayCoroutine(
                coroutineHost: this,
                appScope: _appScope,
                recording: _recording,
                options: options,
                themeController: null, // Preserve active game's live theme & colorblind palette as-is.
                encoder: new GifReplayEncoder(),
                cachedCityPrefab: _cachedCityPrefab,
                onCityPrefabLoaded: prefab => _cachedCityPrefab = prefab,
                isCancelled: () => _cancelRequested,
                onProgress: null,
                onComplete: OnReplayRenderComplete,
                syncLiveCamera: true,
                capturePreviewFrames: false,
                createOverlayTexture: CapturePhotoTextOverlayTexture,
                overlayBlitMaterial: photoCopyMat));
        }

        internal bool HandleBackPressed()
        {
            if (!_isGenerating)
            {
                return true;
            }

            // Request cooperative cancellation so ReplayEngine.RenderReplayCoroutine runs its
            // full finally block (releasing replayGame, replayCityDef, RenderTextures, and
            // restoring GameCamera + active city) before PhotoScreen plays its return animation.
            _cancelRequested = true;
            _popBackAfterCancel = true;
            return false;
        }

        internal void OnPhotoScreenTransitionOut()
        {
            if (_isGenerating)
            {
                _cancelRequested = true;
            }
        }

        internal void OnPhotoScreenTransitionedOut()
        {
            RestorePhotoScreenToVanilla();
            CleanupAndDestroySelf();
        }

        // =====================================================================
        // Automated test helpers
        // =====================================================================

        internal void TestTogglePins(bool enabled)
        {
            TouchToggle pinToggle = _photoScreen != null ? PinToggleButtonField?.GetValue(_photoScreen) as TouchToggle : null;
            if (pinToggle != null)
            {
                pinToggle.Set(enabled, sendCallback: true);
            }
        }

        internal void TestSetTitleOption(int optionIndex)
        {
            SymbolOptionButton titleOpt = _photoScreen != null ? TitleOptionButtonField?.GetValue(_photoScreen) as SymbolOptionButton : null;
            if (titleOpt != null)
            {
                titleOpt.SetOption(optionIndex, true, true);
            }
        }

        internal void TestClickCreateGif()
        {
            if (_photoScreen != null)
            {
                _photoScreen.OnTakePhoto();
            }
        }

        internal void TestClickBack()
        {
            if (_photoScreen != null)
            {
                _photoScreen.OnBack();
            }
        }

        // =====================================================================
        // Completion, auto-save, and vanilla MovieScreen confirmation popup
        // =====================================================================

        private void OnReplayRenderComplete(ReplayRenderResult result)
        {
            _renderCoroutine = null;
            _isGenerating = false;
            _lastRenderResult = result;

            ResyncActiveCityPins();
            SetGeneratingUiState(false);

            bool shouldPopBack = _popBackAfterCancel;
            _popBackAfterCancel = false;

            if (result == null || result.Cancelled)
            {
                result?.DestroyPreviewTextures();
                if (shouldPopBack && _photoScreen != null)
                {
                    _photoScreen.OnBack();
                }

                return;
            }

            if (!result.Succeeded || result.EncodedBytes == null || result.EncodedBytes.Length == 0)
            {
                Plugin.Log?.LogWarning($"ReplayGif generation failed: {result.ErrorMessage ?? "unknown error"}");
                ShowSavePopup(StringId.Moviemode_Popup_Header_Failure, StringId.Moviemode_Failure);
                return;
            }

            SaveRenderedGifAndNotify(result.EncodedBytes);
            result.DestroyPreviewTextures();
        }

        private void SaveRenderedGifAndNotify(byte[] gifBytes)
        {
            if (_appScope == null || _recording?.MapDefinition == null)
            {
                return;
            }

            if (TestSkipDiskSave)
            {
                // In automated headless tests, exercise the exact vanilla confirmation popup
                // without writing stray test GIFs into the user's real Pictures folder.
                ShowSavePopup(StringId.Moviemode_Popup_Header, StringId.PhotoGif_Save_Directory_Steam);
                return;
            }

            ISoftwareCapabilities caps = _appScope.Get<ISoftwareCapabilities>();
            if (caps == null)
            {
                Plugin.Log?.LogWarning("ISoftwareCapabilities unavailable; cannot save GIF.");
                return;
            }

            string folderName = PhotoFolderStringField?.GetValue(_photoScreen) as string;
            if (string.IsNullOrEmpty(folderName))
            {
                StandaloneLocString folderLoc = StandaloneLocString.CreateString(_appScope, StringId.MiniMotorways);
                folderName = folderLoc != null ? folderLoc.ToString() : "Mini Motorways";
                if (folderLoc != null)
                {
                    _appScope.Release(folderLoc);
                }
            }

            StringKey cityKey = _appScope.Get<StringKey>();
            cityKey.InitWithString(_recording.MapDefinition.mapName);
            StandaloneLocString cityLoc = StandaloneLocString.CreateString(_appScope, cityKey);
            string cityTag = cityLoc != null && !string.IsNullOrEmpty(cityLoc.ToString())
                ? cityLoc.ToString()
                : _recording.CityName;

            StringId messageId;
            StringId messageHeaderId;
            bool saved = caps.SaveGif(gifBytes, cityTag, folderName, out messageId, out messageHeaderId);

            if (cityLoc != null)
            {
                _appScope.Release(cityLoc);
            }

            Plugin.Log?.LogInfo($"ReplayGif auto-save: saved={saved}, bytes={gifBytes.Length}, header={messageHeaderId}, msg={messageId}.");

            if (messageId != StringId.None)
            {
                ShowSavePopup(messageHeaderId, messageId);
            }
        }

        private void ShowSavePopup(StringId headerId, StringId messageId)
        {
            PopupStack popupStack = (_photoScreen != null ? ScreenPopupStackField?.GetValue(_photoScreen) as PopupStack : null)
                ?? _appScope?.Get<PopupStack>();

            if (popupStack == null)
            {
                Plugin.Log?.LogWarning("PopupStack unavailable; cannot show vanilla GIF saved popup.");
                return;
            }

            ChallengeInfoPopup popup = popupStack.PushPopup<ChallengeInfoPopup>(0f, false);
            if (popup != null)
            {
                popup.Initialise(_appScope, headerId, messageId, null);
                _lastSaveTriggeredPopup = true;
            }
        }

        private void ResyncActiveCityPins()
        {
            if (_photoScreen == null)
            {
                return;
            }

            TouchToggle pinToggle = PinToggleButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (pinToggle != null)
            {
                _photoScreen.OnPinToggle(pinToggle.IsOn);
            }
        }

        // =====================================================================
        // PhotoScreen customization (2 centered options, GIF icon, loading anim)
        // =====================================================================

        private void CachePhotoScreenReferences()
        {
            _frameButtonAnchor = FrameButtonAnchorField?.GetValue(_photoScreen) as GameObject;
            GameObject pinAnchor = PinButtonAnchorField?.GetValue(_photoScreen) as GameObject;
            _activeToolbarLayoutRect = pinAnchor != null ? pinAnchor.transform.parent as RectTransform : null;

            SymbolOptionButton frameOpt = FrameOptionButtonField?.GetValue(_photoScreen) as SymbolOptionButton;
            _frameButtonObject = frameOpt != null ? frameOpt.gameObject : null;

            FloatingElement frameFloating = _frameButtonObject != null
                ? _frameButtonObject.GetComponent<FloatingElement>()
                : null;
            if (frameFloating != null && frameFloating.UseInactiveAchorForPosition())
            {
                _frameInactiveAnchor = frameFloating.InactiveAnchor;
                _inactiveToolbarLayoutRect = _frameInactiveAnchor != null
                    ? _frameInactiveAnchor.transform.parent as RectTransform
                    : null;
            }

            SymbolOptionButton titleOpt = TitleOptionButtonField?.GetValue(_photoScreen) as SymbolOptionButton;
            _titleTouchButton = titleOpt != null ? titleOpt.GetComponent<TouchButton>() : null;
            if (_titleTouchButton != null)
            {
                _savedTitleNav = _titleTouchButton.navigation;
                _hasSavedTitleNav = true;
            }

            _takePhotoButton = TakePhotoButtonField?.GetValue(_photoScreen) as TouchButton;
            if (_takePhotoButton != null)
            {
                Transform symT = _takePhotoButton.transform.Find("Symbol");
                Transform hiSymT = _takePhotoButton.transform.Find("HighlightSymbol");
                _symbolImage = symT != null ? symT.GetComponent<Image>() : null;
                _highlightSymbolImage = hiSymT != null ? hiSymT.GetComponent<Image>() : null;

                if (_symbolImage != null)
                {
                    _savedSymbolSprite = _symbolImage.sprite;
                    _savedSymbolPreserveAspect = _symbolImage.preserveAspect;
                }

                if (_highlightSymbolImage != null)
                {
                    _savedHighlightSymbolSprite = _highlightSymbolImage.sprite;
                    _savedHighlightPreserveAspect = _highlightSymbolImage.preserveAspect;
                }
            }
        }

        private void ApplyReplayPhotoLayout()
        {
            if (_photoScreen == null)
            {
                return;
            }

            // Hide the Frame option (always no frame) and its inactive slide-out anchor so the
            // VerticalLayoutGroup(MiddleCenter) automatically centers the remaining 2 options.
            if (_frameButtonAnchor != null && _frameButtonAnchor.activeSelf)
            {
                _frameButtonAnchor.SetActive(false);
            }

            if (_frameInactiveAnchor != null && _frameInactiveAnchor.activeSelf)
            {
                _frameInactiveAnchor.SetActive(false);
            }

            if (_frameButtonObject != null && _frameButtonObject.activeSelf)
            {
                _frameButtonObject.SetActive(false);
            }

            // Force full canvas + layout rebuild on both active and inactive VerticalLayoutGroups
            // so anchors always center accurately for the current resolution / aspect ratio.
            Canvas.ForceUpdateCanvases();
            RebuildToolbarLayouts();

            // Keep keyboard/controller vertical navigation coherent across the hidden Frame button.
            if (_titleTouchButton != null && _hasSavedTitleNav)
            {
                Navigation nav = _titleTouchButton.navigation;
                nav.selectOnDown = ResolveNextSelectableBelowTitle();
                _titleTouchButton.navigation = nav;
            }
        }

        private void RebuildToolbarLayouts()
        {
            if (_activeToolbarLayoutRect != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_activeToolbarLayoutRect);
            }

            if (_inactiveToolbarLayoutRect != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(_inactiveToolbarLayoutRect);
            }
        }

        private Selectable ResolveNextSelectableBelowTitle()
        {
            TouchButton challengeBtn = ChallengeButtonField?.GetValue(_photoScreen) as TouchButton;
            if (challengeBtn != null && challengeBtn.gameObject.activeInHierarchy) return challengeBtn;

            TouchToggle endlessBtn = EndlessOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (endlessBtn != null && endlessBtn.gameObject.activeInHierarchy) return endlessBtn;

            TouchToggle expertBtn = ExpertOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (expertBtn != null && expertBtn.gameObject.activeInHierarchy) return expertBtn;

            TouchToggle creativeBtn = CreativeOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (creativeBtn != null && creativeBtn.gameObject.activeInHierarchy) return creativeBtn;

            return null;
        }

        private void DisableAllDecorativeFrames()
        {
            if (_photoScreen == null)
            {
                return;
            }

            SymbolOptionButton frameOpt = FrameOptionButtonField?.GetValue(_photoScreen) as SymbolOptionButton;
            if (frameOpt != null)
            {
                frameOpt.SetOption(0, true, true);
            }

            TouchOptionButton frameTouchOpt = _frameButtonObject != null
                ? _frameButtonObject.GetComponent<TouchOptionButton>()
                : null;
            if (frameTouchOpt != null)
            {
                frameTouchOpt.SetOption(0, true);
            }

            CanvasGroup frameGroup = FrameCanvasGroupField?.GetValue(_photoScreen) as CanvasGroup;
            if (frameGroup != null)
            {
                frameGroup.alpha = 0f;
                Transform frameTransform = frameGroup.transform;
                for (int i = 0; i < frameTransform.childCount; i++)
                {
                    Transform child = frameTransform.GetChild(i);
                    if (child != null && child.gameObject.activeSelf)
                    {
                        child.gameObject.SetActive(false);
                    }
                }
            }
        }

        private void SnapOptionFloatingElements()
        {
            TouchToggle pinToggle = PinToggleButtonField?.GetValue(_photoScreen) as TouchToggle;
            FloatingElement pinFloating = pinToggle != null ? pinToggle.GetComponent<FloatingElement>() : null;
            pinFloating?.Snap();

            SymbolOptionButton titleOpt = TitleOptionButtonField?.GetValue(_photoScreen) as SymbolOptionButton;
            FloatingElement titleFloating = titleOpt != null ? titleOpt.GetComponent<FloatingElement>() : null;
            titleFloating?.Snap();
        }

        private void ApplyGifActionButtonVisuals()
        {
            Sprite gifSprite = GameOverReplayButtonManager.ResolveMovieIconSprite(_screenStack);
            if (gifSprite == null)
            {
                Plugin.Log?.LogWarning("Could not resolve SPR_GifUI_Gif for ReplayGif action button.");
                return;
            }

            if (_symbolImage != null)
            {
                _symbolImage.sprite = gifSprite;
                _symbolImage.preserveAspect = true;
            }

            if (_highlightSymbolImage != null)
            {
                _highlightSymbolImage.sprite = gifSprite;
                _highlightSymbolImage.preserveAspect = true;
            }
        }

        private void CreateLoadingSpinnerInsideActionButton()
        {
            if (_takePhotoButton == null)
            {
                return;
            }

            DestroyLoadingSpinner();

            try
            {
                GameObject moviePrefab = AssetBundleUtility.LoadPrefab("core", "MovieScreen");
                MovieScreen movieScreen = moviePrefab != null ? moviePrefab.GetComponentInChildren<MovieScreen>(true) : null;
                Animator srcPlayAnim = movieScreen != null ? MoviePlayAnimatorField?.GetValue(movieScreen) as Animator : null;
                Sprite loadingSprite = movieScreen != null ? MovieLoadingSpriteField?.GetValue(movieScreen) as Sprite : null;

                if (srcPlayAnim == null || loadingSprite == null)
                {
                    Plugin.Log?.LogWarning("Could not resolve MovieScreen loading animator/sprite.");
                    return;
                }

                // Clone vanilla MovieScreen's Play Button GameObject so we inherit its exact
                // MovieScreenButton Animator controller without touching stripped runtimeAnimatorController setters.
                _loadingSpinnerObj = Instantiate(srcPlayAnim.gameObject, _takePhotoButton.transform, false);
                _loadingSpinnerObj.name = "ReplayGifLoadingSpinner";

                // Remove interactive/theme components so it acts purely as the visual loading indicator.
                TouchButton clonedBtn = _loadingSpinnerObj.GetComponent<TouchButton>();
                if (clonedBtn != null)
                {
                    DestroyImmediate(clonedBtn);
                }

                ThemedComponent clonedTheme = _loadingSpinnerObj.GetComponent<ThemedComponent>();
                if (clonedTheme != null)
                {
                    DestroyImmediate(clonedTheme);
                }

                RectTransform spinnerRt = _loadingSpinnerObj.GetComponent<RectTransform>();
                RectTransform symbolRt = _symbolImage != null ? _symbolImage.rectTransform : null;
                if (spinnerRt != null)
                {
                    spinnerRt.anchorMin = Vector2.zero;
                    spinnerRt.anchorMax = Vector2.one;
                    spinnerRt.pivot = new Vector2(0.5f, 0.5f);
                    spinnerRt.anchoredPosition = Vector2.zero;
                    spinnerRt.sizeDelta = symbolRt != null ? symbolRt.sizeDelta : new Vector2(-30f, -30f);
                    spinnerRt.localScale = Vector3.one;
                    spinnerRt.localRotation = Quaternion.identity;
                }

                _loadingSpinnerImage = _loadingSpinnerObj.GetComponent<Image>();
                if (_loadingSpinnerImage != null)
                {
                    _loadingSpinnerImage.sprite = loadingSprite;
                    _loadingSpinnerImage.preserveAspect = true;
                    _loadingSpinnerImage.raycastTarget = false;
                    _loadingSpinnerImage.enabled = true;
                    if (_symbolImage != null)
                    {
                        _loadingSpinnerImage.color = _symbolImage.color;
                    }
                }

                _loadingSpinnerAnimator = _loadingSpinnerObj.GetComponent<Animator>();
                _loadingSpinnerObj.transform.SetAsLastSibling();
                _loadingSpinnerObj.SetActive(false);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Failed to create MovieScreen loading spinner inside action button: {ex.Message}");
                DestroyLoadingSpinner();
            }
        }

        private void DestroyLoadingSpinner()
        {
            if (_loadingSpinnerObj != null)
            {
                Destroy(_loadingSpinnerObj);
                _loadingSpinnerObj = null;
                _loadingSpinnerImage = null;
                _loadingSpinnerAnimator = null;
            }
        }

        private void SetGeneratingUiState(bool generating)
        {
            if (_photoScreen == null)
            {
                return;
            }

            // Toggle between the GIF icon and vanilla MovieScreen's loading animation on the right-side button.
            if (_symbolImage != null)
            {
                _symbolImage.gameObject.SetActive(!generating);
            }

            if (_highlightSymbolImage != null)
            {
                _highlightSymbolImage.gameObject.SetActive(!generating);
            }

            if (_loadingSpinnerObj != null)
            {
                if (generating && _loadingSpinnerImage != null && _symbolImage != null)
                {
                    _loadingSpinnerImage.color = _symbolImage.color;
                }

                _loadingSpinnerObj.SetActive(generating);
                if (_loadingSpinnerAnimator != null && _loadingSpinnerObj.activeInHierarchy)
                {
                    _loadingSpinnerAnimator.enabled = true;
                    _loadingSpinnerAnimator.SetBool(LoadingAnimatorBool, generating);
                }
            }

            // Lock option toggles while generating so the encoded GIF matches the chosen settings,
            // while keeping the Back button active so the user can cancel anytime.
            TouchToggle pinToggle = PinToggleButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (pinToggle != null) pinToggle.interactable = !generating;

            if (_titleTouchButton != null) _titleTouchButton.interactable = !generating;

            TouchButton challengeBtn = ChallengeButtonField?.GetValue(_photoScreen) as TouchButton;
            if (challengeBtn != null) challengeBtn.interactable = !generating;

            TouchToggle endlessBtn = EndlessOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (endlessBtn != null) endlessBtn.interactable = !generating;

            TouchToggle expertBtn = ExpertOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (expertBtn != null) expertBtn.interactable = !generating;

            TouchToggle creativeBtn = CreativeOptionButtonField?.GetValue(_photoScreen) as TouchToggle;
            if (creativeBtn != null) creativeBtn.interactable = !generating;

            // Hide the viewfinder corner brackets / center focus circle while the live city plays out
            // in the background so playback stays clean and unobstructed.
            CanvasGroup cameraFramer = CameraFramingGroupField?.GetValue(_photoScreen) as CanvasGroup;
            if (cameraFramer != null)
            {
                if (generating)
                {
                    if (cameraFramer.alpha > 0.01f)
                    {
                        _savedCameraFramerAlpha = cameraFramer.alpha;
                    }
                    cameraFramer.alpha = 0f;
                }
                else
                {
                    cameraFramer.alpha = _savedCameraFramerAlpha;
                }
            }
        }

        // =====================================================================
        // Native Photo Mode text overlay capture for GIF frame compositing
        // =====================================================================

        private Texture CapturePhotoTextOverlayTexture(int outWidth, int outHeight, int msaa)
        {
            if (_photoScreen == null)
            {
                return null;
            }

            LocalizedTextUI cityTitle = CityTitleField?.GetValue(_photoScreen) as LocalizedTextUI;
            LocalizedTextUI scoreTitle = ScoreTitleField?.GetValue(_photoScreen) as LocalizedTextUI;
            LocalizedTextUI weekTitle = WeekTitleField?.GetValue(_photoScreen) as LocalizedTextUI;
            LocalizedTextUI challengeTitle = ChallengeTitleTextField?.GetValue(_photoScreen) as LocalizedTextUI;
            GameObject challengeIcons = ChallengeIconContainerField?.GetValue(_photoScreen) as GameObject;

            bool hasTitleText =
                (cityTitle != null && cityTitle.gameObject.activeInHierarchy) ||
                (scoreTitle != null && scoreTitle.gameObject.activeInHierarchy) ||
                (weekTitle != null && weekTitle.gameObject.activeInHierarchy);
            bool hasChallengeOverlay =
                (challengeTitle != null && challengeTitle.gameObject.activeInHierarchy) ||
                (challengeIcons != null && challengeIcons.activeInHierarchy);

            if (!hasTitleText && !hasChallengeOverlay)
            {
                return null;
            }

            Canvas photoCanvas = ScreenCanvasField?.GetValue(_photoScreen) as Canvas;
            GameCamera gameCamera = _appScope?.Get<GameCamera>();
            Camera templateOverlayCam = gameCamera != null ? GameCameraOverlayField?.GetValue(gameCamera) as Camera : null;
            CanvasGroup nonPhotoLayer = NonPhotoLayerField?.GetValue(_photoScreen) as CanvasGroup;
            CanvasGroup frameGroup = FrameCanvasGroupField?.GetValue(_photoScreen) as CanvasGroup;
            CanvasGroup flashGroup = PhotoFlashField?.GetValue(_photoScreen) as CanvasGroup;

            if (photoCanvas == null || templateOverlayCam == null)
            {
                return null;
            }

            GameObject titleContent = cityTitle != null && cityTitle.transform.parent != null
                ? cityTitle.transform.parent.gameObject
                : null;
            GameObject challengeContent = challengeIcons != null && challengeIcons.transform.parent != null
                ? challengeIcons.transform.parent.gameObject
                : null;
            CanvasGroup titleContentCg = titleContent != null ? titleContent.GetComponent<CanvasGroup>() : null;
            CanvasGroup challengeContentCg = challengeContent != null ? challengeContent.GetComponent<CanvasGroup>() : null;

            var savedLayers = new Dictionary<GameObject, int>();
            float prevNonPhotoAlpha = nonPhotoLayer != null ? nonPhotoLayer.alpha : 1f;
            float prevFrameAlpha = frameGroup != null ? frameGroup.alpha : 1f;
            float prevFlashAlpha = flashGroup != null ? flashGroup.alpha : 0f;
            float prevTitleAlpha = titleContentCg != null ? titleContentCg.alpha : 1f;
            float prevChallengeAlpha = challengeContentCg != null ? challengeContentCg.alpha : 1f;
            Camera prevWorldCam = photoCanvas.worldCamera;
            GameObject overlayCamObj = null;
            RenderTexture msaaRT = null;
            RenderTexture resolvedRT = null;

            try
            {
                // Move ONLY PhotoScreen's Canvas + text overlay subtrees onto OverlayLayerId so
                // templateOverlayCam (which culls exclusively OverlayLayerId) captures crisp native
                // Photo Mode text with transparent background and zero stray UI/city elements.
                SetLayerTracked(photoCanvas.gameObject, LayerConstants.OverlayLayerId, savedLayers);
                if (titleContent != null) SetSubtreeLayerTracked(titleContent, LayerConstants.OverlayLayerId, savedLayers);
                if (challengeContent != null) SetSubtreeLayerTracked(challengeContent, LayerConstants.OverlayLayerId, savedLayers);

                if (nonPhotoLayer != null) nonPhotoLayer.alpha = 0f;
                if (frameGroup != null) frameGroup.alpha = 0f;
                if (flashGroup != null) flashGroup.alpha = 0f;
                // Ensure text overlay renders at full opacity even if FadeFrames() is still in progress.
                if (titleContentCg != null) titleContentCg.alpha = 1f;
                if (challengeContentCg != null) challengeContentCg.alpha = 1f;

                int clampedMsaa = Mathf.Clamp(msaa, 1, 4);
                msaaRT = RenderTexture.GetTemporary(outWidth, outHeight, 24, RenderTextureFormat.ARGB32);
                msaaRT.antiAliasing = clampedMsaa;

                overlayCamObj = new GameObject("ReplayGifOverlayCamera");
                Camera overlayCam = overlayCamObj.AddComponent<Camera>();
                overlayCam.CopyFrom(templateOverlayCam);
                overlayCam.clearFlags = CameraClearFlags.SolidColor;
                overlayCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                overlayCam.targetTexture = msaaRT;

                photoCanvas.worldCamera = overlayCam;
                Canvas.ForceUpdateCanvases();
                overlayCam.Render();

                // Resolve into an immutable Texture2D (RGBA32) so the overlay can never be
                // discarded or recycled by Unity's temporary RenderTexture pool across frames.
                RenderTexture readSource = msaaRT;
                if (clampedMsaa > 1)
                {
                    resolvedRT = RenderTexture.GetTemporary(outWidth, outHeight, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(msaaRT, resolvedRT);
                    readSource = resolvedRT;
                }

                RenderTexture prevActive = RenderTexture.active;
                RenderTexture.active = readSource;
                var overlayTex = new Texture2D(outWidth, outHeight, TextureFormat.RGBA32, false);
                overlayTex.wrapMode = TextureWrapMode.Clamp;
                overlayTex.filterMode = FilterMode.Bilinear;
                overlayTex.ReadPixels(new Rect(0f, 0f, outWidth, outHeight), 0, 0);
                overlayTex.Apply(false, false);
                RenderTexture.active = prevActive;

                return overlayTex;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"CapturePhotoTextOverlayTexture failed: {ex.Message}");
                return null;
            }
            finally
            {
                photoCanvas.worldCamera = prevWorldCam;
                if (nonPhotoLayer != null) nonPhotoLayer.alpha = prevNonPhotoAlpha;
                if (frameGroup != null) frameGroup.alpha = prevFrameAlpha;
                if (flashGroup != null) flashGroup.alpha = prevFlashAlpha;
                if (titleContentCg != null) titleContentCg.alpha = prevTitleAlpha;
                if (challengeContentCg != null) challengeContentCg.alpha = prevChallengeAlpha;

                foreach (KeyValuePair<GameObject, int> kv in savedLayers)
                {
                    if (kv.Key != null)
                    {
                        kv.Key.layer = kv.Value;
                    }
                }

                Canvas.ForceUpdateCanvases();

                if (resolvedRT != null)
                {
                    RenderTexture.ReleaseTemporary(resolvedRT);
                }

                if (msaaRT != null)
                {
                    RenderTexture.ReleaseTemporary(msaaRT);
                }

                if (overlayCamObj != null)
                {
                    Destroy(overlayCamObj);
                }
            }
        }

        private static void SetLayerTracked(GameObject go, int newLayer, Dictionary<GameObject, int> saved)
        {
            if (go == null) return;
            if (!saved.ContainsKey(go))
            {
                saved[go] = go.layer;
            }
            go.layer = newLayer;
        }

        private static void SetSubtreeLayerTracked(GameObject root, int newLayer, Dictionary<GameObject, int> saved)
        {
            if (root == null) return;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null)
                {
                    SetLayerTracked(all[i].gameObject, newLayer, saved);
                }
            }
        }

        // =====================================================================
        // Vanilla PhotoScreen restoration & shutdown
        // =====================================================================

        private void RestorePhotoScreenToVanilla()
        {
            if (!_attached || _photoScreen == null)
            {
                return;
            }

            SetGeneratingUiState(false);
            DestroyLoadingSpinner();

            // Restore original camera shutter icon sprites & preserveAspect.
            if (_symbolImage != null && _savedSymbolSprite != null)
            {
                _symbolImage.sprite = _savedSymbolSprite;
                _symbolImage.preserveAspect = _savedSymbolPreserveAspect;
                _symbolImage.gameObject.SetActive(true);
            }

            if (_highlightSymbolImage != null && _savedHighlightSymbolSprite != null)
            {
                _highlightSymbolImage.sprite = _savedHighlightSymbolSprite;
                _highlightSymbolImage.preserveAspect = _savedHighlightPreserveAspect;
                _highlightSymbolImage.gameObject.SetActive(true);
            }

            // Restore Frame option button & its anchors so standard Photo Mode works untouched.
            if (_frameInactiveAnchor != null)
            {
                _frameInactiveAnchor.SetActive(true);
                if (_frameInactiveAnchor.transform.parent is RectTransform inactiveLayoutRect)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(inactiveLayoutRect);
                }
            }

            if (_frameButtonObject != null)
            {
                _frameButtonObject.SetActive(true);
            }

            if (_titleTouchButton != null && _hasSavedTitleNav)
            {
                _titleTouchButton.navigation = _savedTitleNav;
            }

            _photoScreen = null;
            _attached = false;
        }

        private void ForceShutdown()
        {
            _cancelRequested = true;
            _popBackAfterCancel = false;
            RestorePhotoScreenToVanilla();
            CleanupAndDestroySelf();
        }

        private void CleanupAndDestroySelf()
        {
            if (ReferenceEquals(ActiveInstance, this))
            {
                ActiveInstance = null;
            }

            if (gameObject != null)
            {
                Destroy(gameObject);
            }
        }

        private void OnDestroy()
        {
            _cancelRequested = true;
            _popBackAfterCancel = false;
            RestorePhotoScreenToVanilla();

            if (ReferenceEquals(ActiveInstance, this))
            {
                ActiveInstance = null;
            }
        }
    }

    // =========================================================================
    // Harmony patches hooking Mini Motorways' native PhotoScreen ONLY while
    // ReplayGifEditorUI.ActiveInstance is active (vanilla Photo Mode untouched).
    // =========================================================================

    [HarmonyPatch(typeof(OverlayBaseScreen), nameof(OverlayBaseScreen.TransitionIn))]
    internal static class OverlayBaseScreenReplayTransitionInPatch
    {
        private static void Postfix(OverlayBaseScreen __instance)
        {
            if (__instance is PhotoScreen photoScreen && ReplayGifEditorUI.ActiveInstance != null)
            {
                ReplayGifEditorUI.ActiveInstance.TryAttachOnTransitionIn(photoScreen);
            }
        }
    }

    [HarmonyPatch(typeof(OverlayBaseScreen), nameof(OverlayBaseScreen.SetToolbarVisible))]
    internal static class OverlayBaseScreenReplayToolbarPatch
    {
        private static void Postfix(OverlayBaseScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance))
            {
                ReplayGifEditorUI.ActiveInstance.OnToolbarVisibilityUpdated();
            }
        }
    }

    [HarmonyPatch(typeof(OverlayBaseScreen), nameof(OverlayBaseScreen.ToggleToolbarVisibility))]
    internal static class OverlayBaseScreenReplayToggleToolbarPatch
    {
        private static bool Prefix(OverlayBaseScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance) && ReplayGifEditorUI.ActiveInstance.IsGenerating)
            {
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PhotoScreen), nameof(PhotoScreen.OnTakePhoto))]
    internal static class PhotoScreenReplayCreateGifPatch
    {
        private static bool Prefix(PhotoScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance))
            {
                ReplayGifEditorUI.ActiveInstance.OnCreateGifPressed();
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(OverlayBaseScreen), nameof(OverlayBaseScreen.OnBack))]
    internal static class OverlayBaseScreenReplayBackPatch
    {
        private static bool Prefix(OverlayBaseScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance))
            {
                return ReplayGifEditorUI.ActiveInstance.HandleBackPressed();
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(OverlayBaseScreen), nameof(OverlayBaseScreen.TransitionOut))]
    internal static class OverlayBaseScreenReplayTransitionOutPatch
    {
        private static void Prefix(OverlayBaseScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance))
            {
                ReplayGifEditorUI.ActiveInstance.OnPhotoScreenTransitionOut();
            }
        }
    }

    [HarmonyPatch(typeof(PhotoScreen), nameof(PhotoScreen.OnTransitionedOut))]
    internal static class PhotoScreenReplayTransitionedOutPatch
    {
        private static void Postfix(PhotoScreen __instance)
        {
            if (ReplayGifEditorUI.IsControlling(__instance))
            {
                ReplayGifEditorUI.ActiveInstance.OnPhotoScreenTransitionedOut();
            }
        }
    }
}
