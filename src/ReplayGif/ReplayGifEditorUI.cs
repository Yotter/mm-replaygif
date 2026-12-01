using System;
using System.Collections.Generic;
using System.Reflection;
using Factory;
using HarmonyLib;
using Motorways;
using Motorways.Models;
using Motorways.Themes;
using Motorways.UI;
using Motorways.Views;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Utils;

namespace ReplayGif
{
    /// <summary>
    /// Minimalist timelapse GIF editor styled in Mini Motorways' clean geometric design language:
    /// blurred live-city backdrop (via GameCamera.AddBlurEffect), crisp 9-sliced rounded pill controls,
    /// authentic game font & theme palette, live auto-updating preview when any option changes,
    /// and saving to Pictures/Mini Motorways via ISoftwareCapabilities.SaveGif.
    /// </summary>
    public sealed class ReplayGifEditorUI : MonoBehaviour
    {
        private static readonly FieldInfo GameOverCanvasGroupField =
            AccessTools.Field(typeof(Screens.BaseScalingScreen), "_canvasGroup");

        public static ReplayGifEditorUI ActiveInstance { get; private set; }

        internal bool TestIsRendering => _isRendering;
        internal ReplayRenderResult TestCurrentResult => _currentResult;

        internal void TestTriggerSpeed(ReplaySpeedPreset preset)
        {
            for (int i = 0; i < _speedPills.Count; i++)
            {
                if (_speedPills[i].Value == (int)preset && _speedPills[i].Button != null)
                {
                    _speedPills[i].Button.onClick.Invoke();
                    return;
                }
            }
        }

        internal void TestTriggerPips(ReplayPipMode mode)
        {
            for (int i = 0; i < _pipPills.Count; i++)
            {
                if (_pipPills[i].Value == (int)mode && _pipPills[i].Button != null)
                {
                    _pipPills[i].Button.onClick.Invoke();
                    return;
                }
            }
        }

        internal void TestTriggerTheme(ReplayThemeChoice choice)
        {
            for (int i = 0; i < _themePills.Count; i++)
            {
                if (_themePills[i].Value == (int)choice && _themePills[i].Button != null)
                {
                    _themePills[i].Button.onClick.Invoke();
                    return;
                }
            }
        }

        internal void TestTriggerClose()
        {
            _closeButton?.onClick.Invoke();
        }

        private GameOverScreen _gameOverScreen;
        private IScope _appScope;
        private RunRecording _recording;
        private ReplayThemeController _themeController;
        private ReplayRenderOptions _options;
        private GameObject _cachedCityPrefab;

        private Coroutine _renderCoroutine;
        private bool _cancelRequested;
        private bool _isRendering;
        private bool _restartRenderAfterCancel;
        private bool _closeAfterCancel;
        private bool _isPlayingPreview;
        private int _previewIndex;
        private float _previewTimer;
        private ReplayRenderResult _currentResult;

        private bool _prevGameOverBlocksRaycasts;
        private bool _prevGameOverInteractable;
        private float _prevGameOverAlpha = 1f;
        private bool _prevBlockGameInput;
        private CameraBlurEffect _cameraBlurEffect;
        private GameCamera _gameCamera;
        private bool _cleanedUp;

        // Procedural 9-slice rounded sprites (in-memory only, zero external asset files).
        private readonly List<Texture2D> _proceduralTextures = new List<Texture2D>();
        private readonly List<Sprite> _proceduralSprites = new List<Sprite>();
        private Sprite _cardSprite;
        private Sprite _pillSprite;
        private Sprite _barSprite;

        // UI references
        private Canvas _canvas;
        private TMP_FontAsset _font;
        private Material _fontSharedMaterial;
        private Image _backdropVeil;
        private Image _previewCardBg;
        private Image _previewInnerBg;
        private RawImage _previewImage;
        private AspectRatioFitter _previewAspectFitter;
        private Image _progressTrackImage;
        private Image _progressFillImage;
        private TextMeshProUGUI _titleText;
        private TextMeshProUGUI _subtitleText;
        private TextMeshProUGUI _statusText;
        private TextMeshProUGUI _durationHintText;
        private TextMeshProUGUI _toastText;
        private float _toastTimer;

        private Button _primaryActionButton;
        private TextMeshProUGUI _primaryActionLabel;
        private Image _primaryActionBg;

        private Button _closeButton;
        private TextMeshProUGUI _closeButtonLabel;
        private Image _closeButtonBg;

        private Image _dockBg;
        private readonly List<Image> _segmentTrackBgs = new List<Image>();
        private readonly List<PillButton> _speedPills = new List<PillButton>();
        private readonly List<PillButton> _pipPills = new List<PillButton>();
        private readonly List<PillButton> _themePills = new List<PillButton>();
        private readonly List<TextMeshProUGUI> _sectionLabels = new List<TextMeshProUGUI>();

        private sealed class PillButton
        {
            public Button Button;
            public Image Background;
            public TextMeshProUGUI Label;
            public int Value;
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

            var hostObj = new GameObject("ReplayGifEditorUI");
            DontDestroyOnLoad(hostObj);
            var editor = hostObj.AddComponent<ReplayGifEditorUI>();
            ActiveInstance = editor;
            editor.Initialize(gameOverScreen, appScope, recording);
        }

        public static void CloseIfOpen()
        {
            if (ActiveInstance != null)
            {
                ActiveInstance.RequestClose(immediate: true);
            }
        }

        private void Initialize(GameOverScreen gameOverScreen, IScope appScope, RunRecording recording)
        {
            _gameOverScreen = gameOverScreen;
            _appScope = appScope;
            _recording = recording;

            // Hide and lock underlying GameOverScreen cleanly while editor is open so the blurred city
            // behind the editor is uncluttered (restored verbatim on Close).
            var cg = GameOverCanvasGroupField?.GetValue(_gameOverScreen) as DelegateCanvasGroup;
            if (cg != null && cg.CanvasGroup != null)
            {
                _prevGameOverBlocksRaycasts = cg.CanvasGroup.blocksRaycasts;
                _prevGameOverInteractable = cg.CanvasGroup.interactable;
                _prevGameOverAlpha = cg.Alpha;
                cg.SetBlocksRaycasts(false);
                cg.SetInteractable(false);
                cg.Alpha = 0f;
            }

            // Add native Mini Motorways frosted camera blur behind the editor.
            _gameCamera = _appScope.Get<GameCamera>();
            if (_gameCamera != null)
            {
                _cameraBlurEffect = new CameraBlurEffect(this, 1f, 1f, -1f, -1f);
                _gameCamera.AddBlurEffect(_cameraBlurEffect);
            }

            InputState inputState = _appScope.Get<InputState>();
            if (inputState != null)
            {
                _prevBlockGameInput = inputState.BlockGameInput;
                inputState.BlockGameInput = true;
            }

            _themeController = new ReplayThemeController(_appScope, _recording.MapDefinition);
            _options = new ReplayRenderOptions
            {
                SpeedPreset = ReplaySpeedPreset.Medium75x,
                PipMode = ReplayPipMode.None,
                ThemeChoice = _themeController.InitialChoice
            };

            ResolveGameFont();
            CreateProceduralRoundedSprites();
            BuildMinimalistUI();
            ApplyEditorPalette();
            RefreshSelectionVisuals();
            UpdateDurationHint();

            // Automatically render initial preview with default settings.
            StartRender();
        }

        private void ResolveGameFont()
        {
            TMP_Text sourceText = null;
            if (_gameOverScreen != null)
            {
                if (_gameOverScreen.restartButtonText != null && _gameOverScreen.restartButtonText.TextField != null)
                {
                    sourceText = _gameOverScreen.restartButtonText.TextField;
                }
                else if (_gameOverScreen.textLineOne != null && _gameOverScreen.textLineOne.TextField != null)
                {
                    sourceText = _gameOverScreen.textLineOne.TextField;
                }
                else if (_gameOverScreen.textTitle != null && _gameOverScreen.textTitle.TextField != null)
                {
                    sourceText = _gameOverScreen.textTitle.TextField;
                }
            }

            if (sourceText == null)
            {
                sourceText = FindObjectOfType<TMP_Text>();
            }

            if (sourceText != null)
            {
                _font = sourceText.font;
                _fontSharedMaterial = sourceText.fontSharedMaterial;
            }
        }

        private void CreateProceduralRoundedSprites()
        {
            _cardSprite = CreateRoundedRectSprite(96, 24);
            _pillSprite = CreateRoundedRectSprite(64, 24);
            _barSprite = CreateRoundedRectSprite(32, 12);
        }

        private Sprite CreateRoundedRectSprite(int size, int radius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            var pixels = new Color32[size * size];
            float half = size * 0.5f;
            float r = Mathf.Clamp(radius, 2f, half - 1f);
            float innerHalf = half - r;

            for (int y = 0; y < size; y++)
            {
                float py = y + 0.5f - half;
                float dy = Mathf.Max(Mathf.Abs(py) - innerHalf, 0f);
                for (int x = 0; x < size; x++)
                {
                    float px = x + 0.5f - half;
                    float dx = Mathf.Max(Mathf.Abs(px) - innerHalf, 0f);
                    float dist = Mathf.Sqrt(dx * dx + dy * dy) - r;
                    // Smooth 1px anti-aliased edge
                    float alpha = Mathf.Clamp01(0.5f - dist);
                    byte a = (byte)Mathf.RoundToInt(alpha * 255f);
                    pixels[y * size + x] = new Color32(255, 255, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            _proceduralTextures.Add(tex);

            Vector4 border = new Vector4(radius, radius, radius, radius);
            Sprite sprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, size, size),
                new Vector2(0.5f, 0.5f),
                100f,
                0,
                SpriteMeshType.FullRect,
                border);
            _proceduralSprites.Add(sprite);
            return sprite;
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                RequestClose(immediate: false);
                return;
            }

            if (_toastTimer > 0f)
            {
                _toastTimer -= Time.unscaledDeltaTime;
                if (_toastTimer <= 0f && _toastText != null)
                {
                    _toastText.text = string.Empty;
                }
            }

            if (!_isRendering && _isPlayingPreview && _currentResult != null && _currentResult.PreviewFrames.Count > 1)
            {
                _previewTimer += Time.unscaledDeltaTime;
                float interval = Mathf.Max(0.02f, _currentResult.PreviewFrameInterval);
                if (_previewTimer >= interval)
                {
                    _previewTimer %= interval;
                    _previewIndex = (_previewIndex + 1) % _currentResult.PreviewFrames.Count;
                    if (_previewImage != null)
                    {
                        _previewImage.texture = _currentResult.PreviewFrames[_previewIndex];
                    }
                }
            }
        }

        private void OnDestroy()
        {
            CleanupResources();
            if (ActiveInstance == this)
            {
                ActiveInstance = null;
            }
        }

        private void RequestClose(bool immediate)
        {
            if (_isRendering && !immediate)
            {
                // Cooperative 1-frame cancel so ReplayEngine.finally ALWAYS executes cleanly
                // (restoring GameCamera, city visibility, and freeing native GIF encoder buffers).
                _cancelRequested = true;
                _restartRenderAfterCancel = false;
                _closeAfterCancel = true;
                SetStatus("Closing...");
                return;
            }

            if (_isRendering && _renderCoroutine != null)
            {
                _cancelRequested = true;
                StopCoroutine(_renderCoroutine);
                _renderCoroutine = null;
                _isRendering = false;
            }

            CleanupResources();
            Destroy(gameObject);
        }

        private void CleanupResources()
        {
            if (_cleanedUp)
            {
                return;
            }

            _cleanedUp = true;

            if (_currentResult != null)
            {
                _currentResult.DestroyPreviewTextures();
                _currentResult = null;
            }

            // Release reference to the loaded city prefab asset without destroying the asset itself.
            _cachedCityPrefab = null;

            if (_themeController != null)
            {
                _themeController.Dispose();
                _themeController = null;
            }

            if (_gameCamera != null && _cameraBlurEffect != null)
            {
                try
                {
                    _gameCamera.RemoveBlurEffect(_cameraBlurEffect);
                }
                catch
                {
                    // Ignore if already removed.
                }

                _cameraBlurEffect = null;
            }

            _gameCamera = null;

            if (_gameOverScreen != null)
            {
                var cg = GameOverCanvasGroupField?.GetValue(_gameOverScreen) as DelegateCanvasGroup;
                if (cg != null)
                {
                    cg.Alpha = _prevGameOverAlpha;
                    cg.SetBlocksRaycasts(_prevGameOverBlocksRaycasts);
                    cg.SetInteractable(_prevGameOverInteractable);
                }

                GameOverReplayButtonManager.SyncVisibility(_gameOverScreen, true);
                _gameOverScreen = null;
            }

            if (_appScope != null)
            {
                InputState inputState = _appScope.Get<InputState>();
                if (inputState != null)
                {
                    inputState.BlockGameInput = _prevBlockGameInput;
                }

                _appScope = null;
            }

            for (int i = 0; i < _proceduralSprites.Count; i++)
            {
                if (_proceduralSprites[i] != null)
                {
                    Destroy(_proceduralSprites[i]);
                }
            }
            _proceduralSprites.Clear();

            for (int i = 0; i < _proceduralTextures.Count; i++)
            {
                if (_proceduralTextures[i] != null)
                {
                    Destroy(_proceduralTextures[i]);
                }
            }
            _proceduralTextures.Clear();
        }

        private void RequestRender()
        {
            if (_isRendering)
            {
                // Cancel current render cooperatively; OnRenderComplete will immediately kick off the new render.
                _cancelRequested = true;
                _restartRenderAfterCancel = true;
                SetStatus("Updating preview...");
                return;
            }

            StartRender();
        }

        private void StartRender()
        {
            if (_isRendering || _cleanedUp)
            {
                return;
            }

            if (_currentResult != null)
            {
                _currentResult.DestroyPreviewTextures();
                _currentResult = null;
            }

            _cancelRequested = false;
            _restartRenderAfterCancel = false;
            _isRendering = true;
            _isPlayingPreview = false;
            _previewIndex = 0;
            _previewTimer = 0f;

            SetProgress(0f);
            SetStatus("Rendering timelapse...");
            RefreshActionButtons();

            // Decoupled encoder instantiation (swap GifReplayEncoder for Mp4ReplayEncoder later).
            IReplayEncoder encoder = new GifReplayEncoder();
            ReplayRenderOptions snapshotOptions = _options.Clone();

            _renderCoroutine = StartCoroutine(ReplayEngine.RenderReplayCoroutine(
                this,
                _appScope,
                _recording,
                snapshotOptions,
                _themeController,
                encoder,
                _cachedCityPrefab,
                prefab => _cachedCityPrefab = prefab,
                () => _cancelRequested,
                OnRenderProgress,
                OnRenderComplete));
        }

        private void CancelRender()
        {
            if (_isRendering)
            {
                _cancelRequested = true;
                _restartRenderAfterCancel = false;
                SetStatus("Cancelling...");
            }
        }

        private void OnRenderProgress(float progress, string message, Texture2D latestPreview)
        {
            SetProgress(progress);
            SetStatus(message);

            if (latestPreview != null && _previewImage != null)
            {
                _previewImage.texture = latestPreview;
                _previewImage.color = Color.white;
                if (_previewAspectFitter != null && latestPreview.height > 0)
                {
                    _previewAspectFitter.aspectRatio = (float)latestPreview.width / latestPreview.height;
                }
            }
        }

        private void OnRenderComplete(ReplayRenderResult result)
        {
            _renderCoroutine = null;
            _isRendering = false;

            if (_closeAfterCancel)
            {
                result?.DestroyPreviewTextures();
                CleanupResources();
                Destroy(gameObject);
                return;
            }

            if (_restartRenderAfterCancel)
            {
                result?.DestroyPreviewTextures();
                _restartRenderAfterCancel = false;
                StartRender();
                return;
            }

            if (result == null || result.Cancelled)
            {
                SetProgress(0f);
                SetStatus("Render cancelled - pick an option or click Render.");
                RefreshActionButtons();
                return;
            }

            if (!result.Succeeded)
            {
                SetProgress(0f);
                SetStatus($"Error: {result.ErrorMessage ?? "Render failed."}");
                RefreshActionButtons();
                return;
            }

            _currentResult = result;
            SetProgress(1f);

            float sizeMb = result.EncodedBytes.Length / (1024f * 1024f);
            float durationSec = result.EncodedFrameCount / Mathf.Max(1f, result.FrameRate);
            // Pure ASCII characters supported by the Helvetica Neue TMP atlas (no '|', '~', middle dot, or multiplication sign).
            SetStatus($"{result.Width}x{result.Height}  -  {durationSec:F1}s  -  {sizeMb:F1} MB  (click preview to pause)");

            if (result.PreviewFrames.Count > 0 && _previewImage != null)
            {
                _previewIndex = 0;
                _previewTimer = 0f;
                _previewImage.texture = result.PreviewFrames[0];
                _previewImage.color = Color.white;
                if (_previewAspectFitter != null && result.Height > 0)
                {
                    _previewAspectFitter.aspectRatio = (float)result.Width / result.Height;
                }

                _isPlayingPreview = true;
            }

            RefreshActionButtons();
        }

        private void OnPrimaryActionClicked()
        {
            if (_isRendering)
            {
                CancelRender();
                return;
            }

            if (_currentResult == null || !_currentResult.Succeeded || _currentResult.EncodedBytes == null)
            {
                StartRender();
                return;
            }

            OnSaveClicked();
        }

        private void OnSaveClicked()
        {
            if (_isRendering || _currentResult == null || !_currentResult.Succeeded || _currentResult.EncodedBytes == null)
            {
                return;
            }

            try
            {
                ISoftwareCapabilities caps = _appScope.Get<ISoftwareCapabilities>();
                string folderName = GetLocalizedFolderName();
                string cityDisplayName = GetLocalizedCityName();
                string tag = $"{cityDisplayName}_Timelapse_{_options.SpeedPreset.GetLabel()}";

                bool saved = caps.SaveGif(
                    _currentResult.EncodedBytes,
                    tag,
                    folderName,
                    out StringId messageId,
                    out StringId headerId);

                if (saved)
                {
                    ShowToast($"Saved to Pictures/{folderName}");
                    Plugin.Log?.LogInfo($"Saved timelapse GIF ({_currentResult.EncodedBytes.Length} bytes) for '{tag}' to Pictures/{folderName}.");
                }
                else
                {
                    ShowToast("Failed to save GIF - check folder permissions.");
                    Plugin.Log?.LogWarning($"SaveGif returned false for '{tag}'.");
                }
            }
            catch (Exception ex)
            {
                ShowToast("Error saving GIF - see BepInEx log.");
                Plugin.Log?.LogError($"Exception saving GIF: {ex}");
            }
        }

        private string GetLocalizedFolderName()
        {
            try
            {
                StandaloneLocString loc = StandaloneLocString.CreateString(_appScope, StringId.MiniMotorways);
                if (loc != null)
                {
                    string folder = loc.ToString();
                    _appScope.Release(loc);
                    if (!string.IsNullOrEmpty(folder))
                    {
                        return folder;
                    }
                }
            }
            catch
            {
                // Fallback below.
            }

            return "Mini Motorways";
        }

        private string GetLocalizedCityName()
        {
            try
            {
                if (_recording?.MapDefinition != null)
                {
                    StringKey key = _appScope.Get<StringKey>();
                    key.InitWithString(_recording.MapDefinition.mapName);
                    StandaloneLocString loc = StandaloneLocString.CreateString(_appScope, key);
                    if (loc != null)
                    {
                        string name = loc.ToString();
                        _appScope.Release(loc);
                        if (!string.IsNullOrEmpty(name))
                        {
                            return name;
                        }
                    }
                }
            }
            catch
            {
                // Fallback below.
            }

            return !string.IsNullOrEmpty(_recording?.CityName) ? _recording.CityName : "City";
        }

        private void OnSpeedSelected(ReplaySpeedPreset preset)
        {
            if (_options.SpeedPreset == preset)
            {
                return;
            }

            _options.SpeedPreset = preset;
            RefreshSelectionVisuals();
            UpdateDurationHint();
            RequestRender();
        }

        private void OnPipModeSelected(ReplayPipMode mode)
        {
            if (_options.PipMode == mode)
            {
                return;
            }

            _options.PipMode = mode;
            RefreshSelectionVisuals();
            RequestRender();
        }

        private void OnThemeSelected(ReplayThemeChoice choice)
        {
            if (_options.ThemeChoice == choice)
            {
                return;
            }

            _options.ThemeChoice = choice;
            _themeController?.Apply(choice);
            ApplyEditorPalette();
            RefreshSelectionVisuals();
            RequestRender();
        }

        private void OnPreviewClicked()
        {
            if (_isRendering || _currentResult == null || _currentResult.PreviewFrames.Count <= 1)
            {
                return;
            }

            _isPlayingPreview = !_isPlayingPreview;
            ShowToast(_isPlayingPreview ? "Playing" : "Paused");
        }

        private void UpdateDurationHint()
        {
            if (_durationHintText == null || _recording == null)
            {
                return;
            }

            float estSec = _recording.EstimateOutputDurationSeconds(_options.SpeedMultiplier);
            _durationHintText.text = $"{estSec:F1}s";
        }

        private void SetProgress(float progress)
        {
            if (_progressFillImage != null)
            {
                RectTransform rt = _progressFillImage.rectTransform;
                rt.anchorMax = new Vector2(Mathf.Clamp01(progress), 1f);
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }
        }

        private void SetStatus(string text)
        {
            if (_statusText != null)
            {
                _statusText.text = text ?? string.Empty;
            }
        }

        private void ShowToast(string message)
        {
            if (_toastText != null)
            {
                _toastText.text = message ?? string.Empty;
                _toastTimer = 4f;
            }
        }

        private void BuildMinimalistUI()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 50;

            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            gameObject.AddComponent<GraphicRaycaster>();

            // Soft translucent theme veil over the blurred live city (matching Mini Motorways menu overlays).
            GameObject backdropObj = CreateRect("BackdropVeil", transform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _backdropVeil = backdropObj.AddComponent<Image>();

            // Top bar
            GameObject topBar = CreateRect("TopBar", backdropObj.transform, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(72f, -96f), new Vector2(-72f, -28f));

            string cityTitle = GetLocalizedCityName();
            int days = ClockModel.SecondsToDays(_recording.FinalSimTime);
            GameObject titleObj = CreateRect("Title", topBar.transform, new Vector2(0f, 0.36f), new Vector2(0.75f, 1f), Vector2.zero, Vector2.zero);
            _titleText = CreateLabel(titleObj, $"{cityTitle} - Timelapse", 34f, FontStyles.Normal, TextAlignmentOptions.Left);

            string subtitle = $"Day {days}  -  {_recording.InGameDurationSeconds / 60.0:F1} min run";
            if (_themeController != null && _themeController.IsColorblindActive)
            {
                subtitle += "  -  Colorblind palette";
            }

            GameObject subObj = CreateRect("Subtitle", topBar.transform, new Vector2(0f, 0f), new Vector2(0.75f, 0.40f), Vector2.zero, Vector2.zero);
            _subtitleText = CreateLabel(subObj, subtitle, 18f, FontStyles.Normal, TextAlignmentOptions.Left);

            // Top-right rounded Back pill button
            GameObject closeObj = CreateRect("CloseButton", topBar.transform, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(-126f, -24f), new Vector2(0f, 24f));
            _closeButton = CreatePillButton(closeObj, "Back", 19f, out _closeButtonBg, out _closeButtonLabel);
            _closeButton.onClick.AddListener(() => RequestClose(immediate: false));

            // Center Polaroid/print-style matted preview card with rounded corners
            GameObject previewCard = CreateRect(
                "PreviewCard",
                backdropObj.transform,
                new Vector2(0.09f, 0.21f),
                new Vector2(0.91f, 0.875f),
                Vector2.zero,
                Vector2.zero);
            _previewCardBg = previewCard.AddComponent<Image>();
            ApplySlicedSprite(_previewCardBg, _cardSprite);

            GameObject innerBgObj = CreateRect("PreviewInner", previewCard.transform, Vector2.zero, Vector2.one, new Vector2(16f, 22f), new Vector2(-16f, -16f));
            _previewInnerBg = innerBgObj.AddComponent<Image>();
            ApplySlicedSprite(_previewInnerBg, _barSprite);

            GameObject rawObj = CreateRect("PreviewImage", innerBgObj.transform, Vector2.zero, Vector2.one, new Vector2(4f, 4f), new Vector2(-4f, -4f));
            _previewImage = rawObj.AddComponent<RawImage>();
            _previewImage.color = new Color(1f, 1f, 1f, 0f);
            _previewAspectFitter = rawObj.AddComponent<AspectRatioFitter>();
            _previewAspectFitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
            _previewAspectFitter.aspectRatio = 16f / 9f;

            Button previewClickBtn = innerBgObj.AddComponent<Button>();
            previewClickBtn.transition = Selectable.Transition.None;
            previewClickBtn.onClick.AddListener(OnPreviewClicked);

            // Thin rounded progress bar embedded cleanly along bottom edge of preview card
            GameObject progTrack = CreateRect(
                "ProgressTrack",
                previewCard.transform,
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(20f, 8f),
                new Vector2(-20f, 15f));
            _progressTrackImage = progTrack.AddComponent<Image>();
            ApplySlicedSprite(_progressTrackImage, _barSprite);

            GameObject progFill = CreateRect("ProgressFill", progTrack.transform, Vector2.zero, new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            _progressFillImage = progFill.AddComponent<Image>();
            ApplySlicedSprite(_progressFillImage, _barSprite);

            // Clean status + toast row right beneath preview card
            GameObject statusRow = CreateRect(
                "StatusRow",
                backdropObj.transform,
                new Vector2(0.09f, 0.162f),
                new Vector2(0.91f, 0.202f),
                Vector2.zero,
                Vector2.zero);

            GameObject statusObj = CreateRect("StatusText", statusRow.transform, new Vector2(0f, 0f), new Vector2(0.68f, 1f), Vector2.zero, Vector2.zero);
            _statusText = CreateLabel(statusObj, string.Empty, 17f, FontStyles.Normal, TextAlignmentOptions.Left);

            GameObject toastObj = CreateRect("ToastText", statusRow.transform, new Vector2(0.68f, 0f), new Vector2(1f, 1f), Vector2.zero, Vector2.zero);
            _toastText = CreateLabel(toastObj, string.Empty, 17f, FontStyles.Normal, TextAlignmentOptions.Right);

            // Floating rounded bottom control dock
            GameObject dockObj = CreateRect(
                "ControlDock",
                backdropObj.transform,
                new Vector2(0.09f, 0.038f),
                new Vector2(0.91f, 0.152f),
                Vector2.zero,
                Vector2.zero);
            _dockBg = dockObj.AddComponent<Image>();
            ApplySlicedSprite(_dockBg, _cardSprite);

            var barLayout = dockObj.AddComponent<HorizontalLayoutGroup>();
            barLayout.padding = new RectOffset(28, 28, 16, 16);
            barLayout.spacing = 26f;
            barLayout.childAlignment = TextAnchor.MiddleLeft;
            barLayout.childForceExpandWidth = false;
            barLayout.childForceExpandHeight = true;
            barLayout.childControlWidth = true;
            barLayout.childControlHeight = true;

            // Group 1: Speed (25x | 75x | 200x)
            Transform speedGroup = CreateSegmentedGroup(dockObj.transform, "SPEED", 310f, out _durationHintText);
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Slow25x.GetLabel(), (int)ReplaySpeedPreset.Slow25x, () => OnSpeedSelected(ReplaySpeedPreset.Slow25x));
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Medium75x.GetLabel(), (int)ReplaySpeedPreset.Medium75x, () => OnSpeedSelected(ReplaySpeedPreset.Medium75x));
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Fast200x.GetLabel(), (int)ReplaySpeedPreset.Fast200x, () => OnSpeedSelected(ReplaySpeedPreset.Fast200x));

            // Group 2: Pips (None | Overflow | All)
            Transform pipGroup = CreateSegmentedGroup(dockObj.transform, "PIPS", 340f, out _);
            AddPill(pipGroup, _pipPills, ReplayPipMode.None.GetLabel(), (int)ReplayPipMode.None, () => OnPipModeSelected(ReplayPipMode.None));
            AddPill(pipGroup, _pipPills, ReplayPipMode.OverflowOnly.GetLabel(), (int)ReplayPipMode.OverflowOnly, () => OnPipModeSelected(ReplayPipMode.OverflowOnly));
            AddPill(pipGroup, _pipPills, ReplayPipMode.All.GetLabel(), (int)ReplayPipMode.All, () => OnPipModeSelected(ReplayPipMode.All));

            // Group 3: Theme (Light | Dark | Standard)
            Transform themeGroup = CreateSegmentedGroup(dockObj.transform, "THEME", 340f, out _);
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Light.GetLabel(), (int)ReplayThemeChoice.Light, () => OnThemeSelected(ReplayThemeChoice.Light));
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Dark.GetLabel(), (int)ReplayThemeChoice.Dark, () => OnThemeSelected(ReplayThemeChoice.Dark));
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Standard.GetLabel(), (int)ReplayThemeChoice.Standard, () => OnThemeSelected(ReplayThemeChoice.Standard));

            // Flexible spacer pushing Save GIF button cleanly to the right
            GameObject spacer = new GameObject("Spacer");
            spacer.transform.SetParent(dockObj.transform, false);
            var spacerLE = spacer.AddComponent<LayoutElement>();
            spacerLE.flexibleWidth = 1f;

            // Primary action pill button (Save GIF / Cancel while rendering)
            GameObject primaryBtnObj = new GameObject("PrimaryActionButton");
            primaryBtnObj.transform.SetParent(dockObj.transform, false);
            var primaryLE = primaryBtnObj.AddComponent<LayoutElement>();
            primaryLE.preferredWidth = 190f;
            primaryLE.preferredHeight = 52f;
            _primaryActionButton = CreatePillButton(primaryBtnObj, "Save GIF", 20f, out _primaryActionBg, out _primaryActionLabel);
            _primaryActionButton.onClick.AddListener(OnPrimaryActionClicked);
        }

        private Transform CreateSegmentedGroup(Transform parent, string title, float width, out TextMeshProUGUI rightHint)
        {
            GameObject groupObj = new GameObject($"Group_{title}");
            groupObj.transform.SetParent(parent, false);
            var le = groupObj.AddComponent<LayoutElement>();
            le.preferredWidth = width;

            var vLayout = groupObj.AddComponent<VerticalLayoutGroup>();
            vLayout.spacing = 6f;
            vLayout.childControlWidth = true;
            vLayout.childControlHeight = true;
            vLayout.childForceExpandWidth = true;
            vLayout.childForceExpandHeight = false;

            GameObject headerRow = new GameObject("Header");
            headerRow.transform.SetParent(groupObj.transform, false);
            var headerLE = headerRow.AddComponent<LayoutElement>();
            headerLE.preferredHeight = 22f;

            var hHeader = headerRow.AddComponent<HorizontalLayoutGroup>();
            hHeader.padding = new RectOffset(6, 6, 0, 0);
            hHeader.childControlWidth = true;
            hHeader.childControlHeight = true;
            hHeader.childForceExpandWidth = true;

            GameObject lblObj = new GameObject("Label");
            lblObj.transform.SetParent(headerRow.transform, false);
            TextMeshProUGUI lbl = CreateLabel(lblObj, title, 13f, FontStyles.Normal, TextAlignmentOptions.Left);
            lbl.characterSpacing = 6f;
            _sectionLabels.Add(lbl);

            rightHint = null;
            if (title == "SPEED")
            {
                GameObject hintObj = new GameObject("Hint");
                hintObj.transform.SetParent(headerRow.transform, false);
                rightHint = CreateLabel(hintObj, string.Empty, 14f, FontStyles.Normal, TextAlignmentOptions.Right);
                _sectionLabels.Add(rightHint);
            }

            // Rounded recessed pill track holding the 3 options cleanly
            GameObject trackObj = new GameObject("SegmentTrack");
            trackObj.transform.SetParent(groupObj.transform, false);
            var trackLE = trackObj.AddComponent<LayoutElement>();
            trackLE.preferredHeight = 46f;
            Image trackBg = trackObj.AddComponent<Image>();
            ApplySlicedSprite(trackBg, _pillSprite);
            _segmentTrackBgs.Add(trackBg);

            var hLayout = trackObj.AddComponent<HorizontalLayoutGroup>();
            hLayout.padding = new RectOffset(4, 4, 4, 4);
            hLayout.spacing = 4f;
            hLayout.childControlWidth = true;
            hLayout.childControlHeight = true;
            hLayout.childForceExpandWidth = true;
            hLayout.childForceExpandHeight = true;

            return trackObj.transform;
        }

        private void AddPill(Transform parent, List<PillButton> list, string text, int value, Action onClick)
        {
            GameObject obj = new GameObject($"Pill_{text}");
            obj.transform.SetParent(parent, false);

            Button btn = CreatePillButton(obj, text, 17f, out Image bg, out TextMeshProUGUI label);
            btn.onClick.AddListener(() => onClick());

            list.Add(new PillButton
            {
                Button = btn,
                Background = bg,
                Label = label,
                Value = value
            });
        }

        private Button CreatePillButton(GameObject obj, string text, float fontSize, out Image bg, out TextMeshProUGUI label)
        {
            bg = obj.AddComponent<Image>();
            ApplySlicedSprite(bg, _pillSprite);

            Button btn = obj.AddComponent<Button>();
            btn.targetGraphic = bg;

            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(0.94f, 0.94f, 0.94f, 1f);
            cb.pressedColor = new Color(0.86f, 0.86f, 0.86f, 1f);
            cb.disabledColor = new Color(0.85f, 0.85f, 0.85f, 0.55f);
            cb.fadeDuration = 0.08f;
            btn.colors = cb;

            GameObject lblObj = CreateRect("Label", obj.transform, Vector2.zero, Vector2.one, new Vector2(10f, 4f), new Vector2(-10f, -4f));
            label = CreateLabel(lblObj, text, fontSize, FontStyles.Normal, TextAlignmentOptions.Center);
            label.raycastTarget = false;
            return btn;
        }

        private static void ApplySlicedSprite(Image image, Sprite sprite)
        {
            if (image != null && sprite != null)
            {
                image.sprite = sprite;
                image.type = Image.Type.Sliced;
                image.pixelsPerUnitMultiplier = 1f;
            }
        }

        private TextMeshProUGUI CreateLabel(GameObject obj, string text, float size, FontStyles style, TextAlignmentOptions alignment)
        {
            var tmp = obj.AddComponent<TextMeshProUGUI>();
            if (_font != null)
            {
                tmp.font = _font;
                if (_fontSharedMaterial != null)
                {
                    tmp.fontSharedMaterial = _fontSharedMaterial;
                }
            }

            tmp.text = text;
            tmp.fontSize = size;
            tmp.fontStyle = style;
            tmp.alignment = alignment;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            return tmp;
        }

        private static GameObject CreateRect(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 offsetMin, Vector2 offsetMax)
        {
            var obj = new GameObject(name);
            obj.transform.SetParent(parent, false);
            var rt = obj.AddComponent<RectTransform>();
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.offsetMin = offsetMin;
            rt.offsetMax = offsetMax;
            return obj;
        }

        private void ApplyEditorPalette()
        {
            bool isDark = _options.ThemeChoice == ReplayThemeChoice.Dark;
            Theme theme = _themeController?.GetCurrentTheme();

            // Pull authentic Mini Motorways menu colors from the active Theme.
            Color land = TryGetThemeColor(theme, ThemedMaterialType.Land, isDark ? new Color(0.12f, 0.13f, 0.15f) : new Color(0.95f, 0.94f, 0.91f));
            Color cardSurface = TryGetThemeColor(theme, ThemedMaterialType.PrimaryMenu, isDark ? new Color(0.16f, 0.17f, 0.20f) : new Color(0.98f, 0.97f, 0.95f));
            Color trackSurface = TryGetThemeColor(theme, ThemedMaterialType.SecondaryMenu, isDark ? new Color(0.11f, 0.12f, 0.14f) : new Color(0.90f, 0.89f, 0.86f));
            Color primaryText = TryGetThemeColor(theme, ThemedMaterialType.PrimaryText, isDark ? new Color(0.94f, 0.94f, 0.92f) : new Color(0.18f, 0.19f, 0.21f));
            Color secondaryText = TryGetThemeColor(theme, ThemedMaterialType.SecondaryText, isDark ? new Color(0.68f, 0.70f, 0.74f) : new Color(0.45f, 0.47f, 0.50f));
            Color accent = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightGreen, new Color(0.24f, 0.67f, 0.56f));

            // Ensure good luminance separation between cardSurface and trackSurface on all map themes.
            if (ColorDistance(cardSurface, trackSurface) < 0.12f)
            {
                trackSurface = isDark
                    ? Color.Lerp(cardSurface, Color.black, 0.28f)
                    : Color.Lerp(cardSurface, Color.black, 0.08f);
            }

            // Ensure primaryText always has crisp contrast against cardSurface.
            if (ColorDistance(primaryText, cardSurface) < 0.35f)
            {
                primaryText = isDark ? new Color(0.94f, 0.94f, 0.92f) : new Color(0.16f, 0.17f, 0.19f);
                secondaryText = isDark ? new Color(0.70f, 0.72f, 0.75f) : new Color(0.44f, 0.46f, 0.49f);
            }

            // Soft translucent veil letting the GameCamera frosted blur show through naturally.
            if (_backdropVeil != null)
            {
                _backdropVeil.color = new Color(land.r, land.g, land.b, isDark ? 0.62f : 0.55f);
            }

            if (_previewCardBg != null) _previewCardBg.color = new Color(cardSurface.r, cardSurface.g, cardSurface.b, 0.96f);
            if (_previewInnerBg != null) _previewInnerBg.color = land;
            if (_dockBg != null) _dockBg.color = new Color(cardSurface.r, cardSurface.g, cardSurface.b, 0.96f);

            for (int i = 0; i < _segmentTrackBgs.Count; i++)
            {
                if (_segmentTrackBgs[i] != null)
                {
                    _segmentTrackBgs[i].color = trackSurface;
                }
            }

            if (_progressTrackImage != null) _progressTrackImage.color = trackSurface;
            if (_progressFillImage != null) _progressFillImage.color = accent;

            if (_titleText != null) _titleText.color = primaryText;
            if (_subtitleText != null) _subtitleText.color = secondaryText;
            if (_statusText != null) _statusText.color = primaryText;
            if (_toastText != null) _toastText.color = accent;

            for (int i = 0; i < _sectionLabels.Count; i++)
            {
                if (_sectionLabels[i] != null)
                {
                    _sectionLabels[i].color = secondaryText;
                }
            }

            if (_closeButtonBg != null) _closeButtonBg.color = new Color(cardSurface.r, cardSurface.g, cardSurface.b, 0.94f);
            if (_closeButtonLabel != null) _closeButtonLabel.color = primaryText;

            RefreshSelectionVisuals();
            RefreshActionButtons();
        }

        private void RefreshSelectionVisuals()
        {
            bool isDark = _options.ThemeChoice == ReplayThemeChoice.Dark;
            Theme theme = _themeController?.GetCurrentTheme();

            Color primaryText = TryGetThemeColor(theme, ThemedMaterialType.PrimaryText, isDark ? new Color(0.94f, 0.94f, 0.92f) : new Color(0.18f, 0.19f, 0.21f));
            Color cardSurface = TryGetThemeColor(theme, ThemedMaterialType.PrimaryMenu, isDark ? new Color(0.16f, 0.17f, 0.20f) : new Color(0.98f, 0.97f, 0.95f));
            if (ColorDistance(primaryText, cardSurface) < 0.35f)
            {
                primaryText = isDark ? new Color(0.94f, 0.94f, 0.92f) : new Color(0.16f, 0.17f, 0.19f);
            }

            Color activeBg = primaryText;
            Color activeFg = isDark ? new Color(0.12f, 0.13f, 0.15f) : new Color(0.98f, 0.98f, 0.97f);
            Color inactiveBg = new Color(0f, 0f, 0f, 0f);
            Color inactiveFg = primaryText;

            ApplyPillStates(_speedPills, (int)_options.SpeedPreset, activeBg, activeFg, inactiveBg, inactiveFg);
            ApplyPillStates(_pipPills, (int)_options.PipMode, activeBg, activeFg, inactiveBg, inactiveFg);
            ApplyPillStates(_themePills, (int)_options.ThemeChoice, activeBg, activeFg, inactiveBg, inactiveFg);
        }

        private static void ApplyPillStates(List<PillButton> pills, int selectedVal, Color activeBg, Color activeFg, Color inactiveBg, Color inactiveFg)
        {
            for (int i = 0; i < pills.Count; i++)
            {
                PillButton pill = pills[i];
                bool selected = pill.Value == selectedVal;
                pill.Background.color = selected ? activeBg : inactiveBg;
                pill.Label.color = selected ? activeFg : inactiveFg;
                // Keep pills always responsive so switching options mid-render immediately restarts cleanly.
                pill.Button.interactable = true;
            }
        }

        private void RefreshActionButtons()
        {
            bool isDark = _options.ThemeChoice == ReplayThemeChoice.Dark;
            Theme theme = _themeController?.GetCurrentTheme();
            Color accent = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightGreen, new Color(0.24f, 0.67f, 0.56f));
            Color warn = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightRed, new Color(0.84f, 0.30f, 0.28f));
            Color neutralBg = isDark ? new Color(1f, 1f, 1f, 0.14f) : new Color(0f, 0f, 0f, 0.10f);
            Color neutralFg = isDark ? new Color(0.92f, 0.92f, 0.90f) : new Color(0.18f, 0.20f, 0.23f);

            if (_primaryActionButton == null || _primaryActionBg == null || _primaryActionLabel == null)
            {
                return;
            }

            if (_isRendering)
            {
                _primaryActionButton.interactable = true;
                _primaryActionLabel.text = "Cancel";
                _primaryActionBg.color = warn;
                _primaryActionLabel.color = Color.white;
                return;
            }

            bool hasGif = _currentResult != null && _currentResult.Succeeded && _currentResult.EncodedBytes != null;
            if (hasGif)
            {
                _primaryActionButton.interactable = true;
                _primaryActionLabel.text = "Save GIF";
                _primaryActionBg.color = accent;
                _primaryActionLabel.color = Color.white;
            }
            else
            {
                _primaryActionButton.interactable = true;
                _primaryActionLabel.text = "Render";
                _primaryActionBg.color = neutralBg;
                _primaryActionLabel.color = neutralFg;
            }
        }

        private static float ColorDistance(Color a, Color b)
        {
            return Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b);
        }

        private static Color TryGetThemeColor(Theme theme, ThemedMaterialType type, Color fallback)
        {
            if (theme == null)
            {
                return fallback;
            }

            try
            {
                Color c = theme.GetColor(type, "_Color");
                if (c != Color.magenta)
                {
                    return c;
                }
            }
            catch
            {
                // Fallback below.
            }

            return fallback;
        }
    }

    /// <summary>
    /// Suppresses Mini Motorways' native menu Back action (Esc / controller B) while our GIF editor
    /// overlay is open so pressing Esc closes only the GIF editor and never leaks to GameOverScreen.
    /// </summary>
    [HarmonyPatch(typeof(MotorwaysMenuNavigation), nameof(MotorwaysMenuNavigation.BackActivated))]
    internal static class ReplayEditorBackActionGuardPatch
    {
        private static bool Prefix()
        {
            return ReplayGifEditorUI.ActiveInstance == null;
        }
    }
}
