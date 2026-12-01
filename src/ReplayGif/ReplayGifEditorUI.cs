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
    /// Minimalist timelapse GIF editor matching Mini Motorways' clean geometric aesthetic.
    /// Allows configuring Speed (25x/75x/200x), Pips (None/Overflow/All), and Theme (Light/Dark/Standard,
    /// respecting Colorblind palette if active), previews the rendered timelapse, and saves to the standard
    /// Pictures\Mini Motorways directory via ISoftwareCapabilities.SaveGif.
    /// </summary>
    public sealed class ReplayGifEditorUI : MonoBehaviour
    {
        private static readonly FieldInfo GameOverCanvasGroupField =
            AccessTools.Field(typeof(Screens.BaseScalingScreen), "_canvasGroup");

        public static ReplayGifEditorUI ActiveInstance { get; private set; }

        private GameOverScreen _gameOverScreen;
        private IScope _appScope;
        private RunRecording _recording;
        private ReplayThemeController _themeController;
        private ReplayRenderOptions _options;

        private Coroutine _renderCoroutine;
        private bool _cancelRequested;
        private bool _isRendering;
        private bool _settingsDirty;
        private bool _isPlayingPreview;
        private int _previewIndex;
        private float _previewTimer;
        private ReplayRenderResult _currentResult;

        private bool _prevGameOverBlocksRaycasts;
        private bool _prevGameOverInteractable;
        private bool _prevBlockGameInput;

        // UI references
        private Canvas _canvas;
        private TMP_FontAsset _font;
        private Image _backdropImage;
        private Image _frameBorderImage;
        private Image _previewBgImage;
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

        private Button _renderButton;
        private TextMeshProUGUI _renderButtonLabel;
        private Image _renderButtonBg;

        private Button _saveButton;
        private TextMeshProUGUI _saveButtonLabel;
        private Image _saveButtonBg;

        private Button _closeButton;
        private TextMeshProUGUI _closeButtonLabel;
        private Image _closeButtonBg;

        private readonly List<PillButton> _speedPills = new List<PillButton>();
        private readonly List<PillButton> _pipPills = new List<PillButton>();
        private readonly List<PillButton> _themePills = new List<PillButton>();
        private readonly List<TextMeshProUGUI> _sectionLabels = new List<TextMeshProUGUI>();
        private Image _controlBarBg;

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
                ActiveInstance.Close();
            }
        }

        private void Initialize(GameOverScreen gameOverScreen, IScope appScope, RunRecording recording)
        {
            _gameOverScreen = gameOverScreen;
            _appScope = appScope;
            _recording = recording;

            // Lock underlying GameOverScreen interaction while editor is open.
            var cg = GameOverCanvasGroupField?.GetValue(_gameOverScreen) as DelegateCanvasGroup;
            if (cg != null && cg.CanvasGroup != null)
            {
                _prevGameOverBlocksRaycasts = cg.CanvasGroup.blocksRaycasts;
                _prevGameOverInteractable = cg.CanvasGroup.interactable;
                cg.SetBlocksRaycasts(false);
                cg.SetInteractable(false);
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

            _font = ResolveGameFont();
            BuildMinimalistUI();
            ApplyEditorPalette();
            RefreshSelectionVisuals();
            UpdateDurationHint();

            // Automatically render the initial preview with default settings.
            StartRender();
        }

        private TMP_FontAsset ResolveGameFont()
        {
            if (_gameOverScreen != null && _gameOverScreen.textTitle != null && _gameOverScreen.textTitle.TextField != null)
            {
                return _gameOverScreen.textTitle.TextField.font;
            }

            TMP_Text anyText = FindObjectOfType<TMP_Text>();
            return anyText != null ? anyText.font : null;
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Close();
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

        private void Close()
        {
            if (_isRendering)
            {
                _cancelRequested = true;
                if (_renderCoroutine != null)
                {
                    StopCoroutine(_renderCoroutine);
                    _renderCoroutine = null;
                }
            }

            CleanupResources();
            Destroy(gameObject);
        }

        private void CleanupResources()
        {
            if (_currentResult != null)
            {
                _currentResult.DestroyPreviewTextures();
                _currentResult = null;
            }

            if (_themeController != null)
            {
                _themeController.Dispose();
                _themeController = null;
            }

            if (_gameOverScreen != null)
            {
                var cg = GameOverCanvasGroupField?.GetValue(_gameOverScreen) as DelegateCanvasGroup;
                if (cg != null)
                {
                    cg.SetBlocksRaycasts(_prevGameOverBlocksRaycasts);
                    cg.SetInteractable(_prevGameOverInteractable);
                }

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
        }

        private void StartRender()
        {
            if (_isRendering)
            {
                return;
            }

            if (_currentResult != null)
            {
                _currentResult.DestroyPreviewTextures();
                _currentResult = null;
            }

            _cancelRequested = false;
            _isRendering = true;
            _settingsDirty = false;
            _isPlayingPreview = false;
            _previewIndex = 0;
            _previewTimer = 0f;

            SetProgress(0f);
            SetStatus("Preparing timelapse...");
            RefreshActionButtons();

            // Decoupled encoder instantiation (swap GifReplayEncoder for Mp4ReplayEncoder later).
            IReplayEncoder encoder = new GifReplayEncoder();
            ReplayRenderOptions snapshotOptions = _options.Clone();

            _renderCoroutine = StartCoroutine(ReplayEngine.RenderReplayCoroutine(
                _appScope,
                _recording,
                snapshotOptions,
                _themeController,
                encoder,
                () => _cancelRequested,
                OnRenderProgress,
                OnRenderComplete));
        }

        private void CancelRender()
        {
            if (_isRendering)
            {
                _cancelRequested = true;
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

            if (result == null || result.Cancelled)
            {
                SetProgress(0f);
                SetStatus("Cancelled — press Render to generate");
                _settingsDirty = true;
                RefreshActionButtons();
                return;
            }

            if (!result.Succeeded)
            {
                SetProgress(0f);
                SetStatus($"Error: {result.ErrorMessage ?? "Render failed."}");
                _settingsDirty = true;
                RefreshActionButtons();
                return;
            }

            _currentResult = result;
            SetProgress(1f);

            float sizeMb = result.EncodedBytes.Length / (1024f * 1024f);
            float durationSec = result.EncodedFrameCount / Mathf.Max(1f, result.FrameRate);
            SetStatus($"{result.Width}×{result.Height} · {durationSec:F1}s · {sizeMb:F1} MB  (click preview to pause)");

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
                    ShowToast($"Saved GIF to Pictures\\{folderName}");
                    Plugin.Log?.LogInfo($"Saved timelapse GIF ({_currentResult.EncodedBytes.Length} bytes) for '{tag}' to Pictures\\{folderName}.");
                }
                else
                {
                    ShowToast("Failed to save GIF — check folder permissions.");
                    Plugin.Log?.LogWarning($"SaveGif returned false for '{tag}'.");
                }
            }
            catch (Exception ex)
            {
                ShowToast("Error saving GIF — see BepInEx log.");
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
            if (_isRendering || _options.SpeedPreset == preset)
            {
                return;
            }

            _options.SpeedPreset = preset;
            _settingsDirty = true;
            RefreshSelectionVisuals();
            UpdateDurationHint();
            RefreshActionButtons();
        }

        private void OnPipModeSelected(ReplayPipMode mode)
        {
            if (_isRendering || _options.PipMode == mode)
            {
                return;
            }

            _options.PipMode = mode;
            _settingsDirty = true;
            RefreshSelectionVisuals();
            RefreshActionButtons();
        }

        private void OnThemeSelected(ReplayThemeChoice choice)
        {
            if (_isRendering || _options.ThemeChoice == choice)
            {
                return;
            }

            _options.ThemeChoice = choice;
            _settingsDirty = true;
            _themeController?.Apply(choice);
            ApplyEditorPalette();
            RefreshSelectionVisuals();
            RefreshActionButtons();
        }

        private void OnPreviewClicked()
        {
            if (_isRendering || _currentResult == null || _currentResult.PreviewFrames.Count <= 1)
            {
                return;
            }

            _isPlayingPreview = !_isPlayingPreview;
            ShowToast(_isPlayingPreview ? "Playing preview" : "Paused preview");
        }

        private void UpdateDurationHint()
        {
            if (_durationHintText == null || _recording == null)
            {
                return;
            }

            float estSec = _recording.EstimateOutputDurationSeconds(_options.SpeedMultiplier);
            _durationHintText.text = $"~{estSec:F1}s";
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

            // Full-screen solid minimalist backdrop
            GameObject backdropObj = CreateRect("Backdrop", transform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _backdropImage = backdropObj.AddComponent<Image>();

            // Top bar
            GameObject topBar = CreateRect("TopBar", backdropObj.transform, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(64f, -96f), new Vector2(-64f, -24f));

            string cityTitle = GetLocalizedCityName();
            int days = ClockModel.SecondsToDays(_recording.FinalSimTime);
            GameObject titleObj = CreateRect("Title", topBar.transform, new Vector2(0f, 0.38f), new Vector2(0.75f, 1f), Vector2.zero, Vector2.zero);
            _titleText = CreateLabel(titleObj, $"{cityTitle} — Timelapse", 34f, FontStyles.Bold, TextAlignmentOptions.Left);

            string subtitle = $"Day {days} · {_recording.InGameDurationSeconds / 60.0:F1} min run";
            if (_themeController != null && _themeController.IsColorblindActive)
            {
                subtitle += " · Colorblind palette active";
            }

            GameObject subObj = CreateRect("Subtitle", topBar.transform, new Vector2(0f, 0f), new Vector2(0.75f, 0.42f), Vector2.zero, Vector2.zero);
            _subtitleText = CreateLabel(subObj, subtitle, 19f, FontStyles.Normal, TextAlignmentOptions.Left);

            // Top-right Close / Back button
            GameObject closeObj = CreateRect("CloseButton", topBar.transform, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f), new Vector2(-130f, -24f), new Vector2(0f, 24f));
            _closeButton = CreateStyledButton(closeObj, "Back", 20f, out _closeButtonBg, out _closeButtonLabel);
            _closeButton.onClick.AddListener(Close);

            // Center framed preview container
            GameObject previewContainer = CreateRect(
                "PreviewContainer",
                backdropObj.transform,
                new Vector2(0.08f, 0.21f),
                new Vector2(0.92f, 0.87f),
                Vector2.zero,
                Vector2.zero);

            GameObject borderObj = CreateRect("PreviewBorder", previewContainer.transform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            _frameBorderImage = borderObj.AddComponent<Image>();

            GameObject innerBgObj = CreateRect("PreviewBg", borderObj.transform, Vector2.zero, Vector2.one, new Vector2(4f, 4f), new Vector2(-4f, -4f));
            _previewBgImage = innerBgObj.AddComponent<Image>();

            GameObject rawObj = CreateRect("PreviewImage", innerBgObj.transform, Vector2.zero, Vector2.one, new Vector2(12f, 12f), new Vector2(-12f, -12f));
            _previewImage = rawObj.AddComponent<RawImage>();
            _previewImage.color = new Color(1f, 1f, 1f, 0f);
            _previewAspectFitter = rawObj.AddComponent<AspectRatioFitter>();
            _previewAspectFitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
            _previewAspectFitter.aspectRatio = 16f / 9f;

            Button previewClickBtn = innerBgObj.AddComponent<Button>();
            previewClickBtn.transition = Selectable.Transition.None;
            previewClickBtn.onClick.AddListener(OnPreviewClicked);

            // Thin minimalist progress bar directly underneath preview
            GameObject progTrack = CreateRect(
                "ProgressTrack",
                backdropObj.transform,
                new Vector2(0.08f, 0.193f),
                new Vector2(0.92f, 0.200f),
                Vector2.zero,
                Vector2.zero);
            _progressTrackImage = progTrack.AddComponent<Image>();

            GameObject progFill = CreateRect("ProgressFill", progTrack.transform, Vector2.zero, new Vector2(0f, 1f), Vector2.zero, Vector2.zero);
            _progressFillImage = progFill.AddComponent<Image>();

            // Status line + Toast line right below progress bar
            GameObject statusRow = CreateRect(
                "StatusRow",
                backdropObj.transform,
                new Vector2(0.08f, 0.145f),
                new Vector2(0.92f, 0.188f),
                Vector2.zero,
                Vector2.zero);

            GameObject statusObj = CreateRect("StatusText", statusRow.transform, new Vector2(0f, 0f), new Vector2(0.65f, 1f), Vector2.zero, Vector2.zero);
            _statusText = CreateLabel(statusObj, string.Empty, 18f, FontStyles.Normal, TextAlignmentOptions.Left);

            GameObject toastObj = CreateRect("ToastText", statusRow.transform, new Vector2(0.65f, 0f), new Vector2(1f, 1f), Vector2.zero, Vector2.zero);
            _toastText = CreateLabel(toastObj, string.Empty, 18f, FontStyles.Bold, TextAlignmentOptions.Right);

            // Bottom minimalist control bar
            GameObject controlBar = CreateRect(
                "ControlBar",
                backdropObj.transform,
                new Vector2(0.08f, 0.035f),
                new Vector2(0.92f, 0.140f),
                Vector2.zero,
                Vector2.zero);
            _controlBarBg = controlBar.AddComponent<Image>();

            var barLayout = controlBar.AddComponent<HorizontalLayoutGroup>();
            barLayout.padding = new RectOffset(24, 24, 14, 14);
            barLayout.spacing = 28f;
            barLayout.childAlignment = TextAnchor.MiddleLeft;
            barLayout.childForceExpandWidth = false;
            barLayout.childForceExpandHeight = true;
            barLayout.childControlWidth = true;
            barLayout.childControlHeight = true;

            // Group 1: Speed (25x | 75x | 200x)
            Transform speedGroup = CreateOptionGroup(controlBar.transform, "SPEED", 310f, out _durationHintText);
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Slow25x.GetLabel(), (int)ReplaySpeedPreset.Slow25x, () => OnSpeedSelected(ReplaySpeedPreset.Slow25x));
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Medium75x.GetLabel(), (int)ReplaySpeedPreset.Medium75x, () => OnSpeedSelected(ReplaySpeedPreset.Medium75x));
            AddPill(speedGroup, _speedPills, ReplaySpeedPreset.Fast200x.GetLabel(), (int)ReplaySpeedPreset.Fast200x, () => OnSpeedSelected(ReplaySpeedPreset.Fast200x));

            // Group 2: Pips (None | Overflow | All)
            Transform pipGroup = CreateOptionGroup(controlBar.transform, "PIPS", 340f, out _);
            AddPill(pipGroup, _pipPills, ReplayPipMode.None.GetLabel(), (int)ReplayPipMode.None, () => OnPipModeSelected(ReplayPipMode.None));
            AddPill(pipGroup, _pipPills, ReplayPipMode.OverflowOnly.GetLabel(), (int)ReplayPipMode.OverflowOnly, () => OnPipModeSelected(ReplayPipMode.OverflowOnly));
            AddPill(pipGroup, _pipPills, ReplayPipMode.All.GetLabel(), (int)ReplayPipMode.All, () => OnPipModeSelected(ReplayPipMode.All));

            // Group 3: Theme (Light | Dark | Standard)
            Transform themeGroup = CreateOptionGroup(controlBar.transform, "THEME", 340f, out _);
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Light.GetLabel(), (int)ReplayThemeChoice.Light, () => OnThemeSelected(ReplayThemeChoice.Light));
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Dark.GetLabel(), (int)ReplayThemeChoice.Dark, () => OnThemeSelected(ReplayThemeChoice.Dark));
            AddPill(themeGroup, _themePills, ReplayThemeChoice.Standard.GetLabel(), (int)ReplayThemeChoice.Standard, () => OnThemeSelected(ReplayThemeChoice.Standard));

            // Flexible spacer pushing Render & Save buttons cleanly to the right
            GameObject spacer = new GameObject("Spacer");
            spacer.transform.SetParent(controlBar.transform, false);
            var spacerLE = spacer.AddComponent<LayoutElement>();
            spacerLE.flexibleWidth = 1f;

            // Render / Cancel button
            GameObject renderBtnObj = new GameObject("RenderButton");
            renderBtnObj.transform.SetParent(controlBar.transform, false);
            var renderLE = renderBtnObj.AddComponent<LayoutElement>();
            renderLE.preferredWidth = 155f;
            renderLE.preferredHeight = 52f;
            _renderButton = CreateStyledButton(renderBtnObj, "Render", 20f, out _renderButtonBg, out _renderButtonLabel);
            _renderButton.onClick.AddListener(() =>
            {
                if (_isRendering)
                {
                    CancelRender();
                }
                else
                {
                    StartRender();
                }
            });

            // Save GIF button
            GameObject saveBtnObj = new GameObject("SaveButton");
            saveBtnObj.transform.SetParent(controlBar.transform, false);
            var saveLE = saveBtnObj.AddComponent<LayoutElement>();
            saveLE.preferredWidth = 175f;
            saveLE.preferredHeight = 52f;
            _saveButton = CreateStyledButton(saveBtnObj, "Save GIF", 20f, out _saveButtonBg, out _saveButtonLabel);
            _saveButton.onClick.AddListener(OnSaveClicked);
        }

        private Transform CreateOptionGroup(Transform parent, string title, float width, out TextMeshProUGUI rightHint)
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
            hHeader.childControlWidth = true;
            hHeader.childControlHeight = true;
            hHeader.childForceExpandWidth = true;

            GameObject lblObj = new GameObject("Label");
            lblObj.transform.SetParent(headerRow.transform, false);
            TextMeshProUGUI lbl = CreateLabel(lblObj, title, 14f, FontStyles.Bold, TextAlignmentOptions.Left);
            _sectionLabels.Add(lbl);

            rightHint = null;
            if (title == "SPEED")
            {
                GameObject hintObj = new GameObject("Hint");
                hintObj.transform.SetParent(headerRow.transform, false);
                rightHint = CreateLabel(hintObj, string.Empty, 14f, FontStyles.Normal, TextAlignmentOptions.Right);
                _sectionLabels.Add(rightHint);
            }

            GameObject rowObj = new GameObject("Buttons");
            rowObj.transform.SetParent(groupObj.transform, false);
            var rowLE = rowObj.AddComponent<LayoutElement>();
            rowLE.preferredHeight = 44f;

            var hLayout = rowObj.AddComponent<HorizontalLayoutGroup>();
            hLayout.spacing = 8f;
            hLayout.childControlWidth = true;
            hLayout.childControlHeight = true;
            hLayout.childForceExpandWidth = true;
            hLayout.childForceExpandHeight = true;

            return rowObj.transform;
        }

        private void AddPill(Transform parent, List<PillButton> list, string text, int value, Action onClick)
        {
            GameObject obj = new GameObject($"Pill_{text}");
            obj.transform.SetParent(parent, false);

            Button btn = CreateStyledButton(obj, text, 17f, out Image bg, out TextMeshProUGUI label);
            btn.onClick.AddListener(() => onClick());

            list.Add(new PillButton
            {
                Button = btn,
                Background = bg,
                Label = label,
                Value = value
            });
        }

        private Button CreateStyledButton(GameObject obj, string text, float fontSize, out Image bg, out TextMeshProUGUI label)
        {
            bg = obj.AddComponent<Image>();
            Button btn = obj.AddComponent<Button>();
            btn.targetGraphic = bg;

            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(0.92f, 0.92f, 0.92f, 1f);
            cb.pressedColor = new Color(0.82f, 0.82f, 0.82f, 1f);
            cb.disabledColor = new Color(0.75f, 0.75f, 0.75f, 0.45f);
            btn.colors = cb;

            GameObject lblObj = CreateRect("Label", obj.transform, Vector2.zero, Vector2.one, new Vector2(8f, 4f), new Vector2(-8f, -4f));
            label = CreateLabel(lblObj, text, fontSize, FontStyles.Bold, TextAlignmentOptions.Center);
            label.raycastTarget = false;
            return btn;
        }

        private TextMeshProUGUI CreateLabel(GameObject obj, string text, float size, FontStyles style, TextAlignmentOptions alignment)
        {
            var tmp = obj.AddComponent<TextMeshProUGUI>();
            if (_font != null)
            {
                tmp.font = _font;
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

            Color bg = TryGetThemeColor(theme, ThemedMaterialType.Land, isDark ? new Color(0.11f, 0.12f, 0.14f) : new Color(0.95f, 0.94f, 0.91f));
            Color surface = isDark ? Color.Lerp(bg, Color.white, 0.08f) : Color.Lerp(bg, Color.black, 0.05f);
            Color border = isDark ? new Color(1f, 1f, 1f, 0.16f) : new Color(0f, 0f, 0f, 0.14f);
            Color fg = isDark ? new Color(0.94f, 0.94f, 0.92f) : new Color(0.16f, 0.17f, 0.19f);
            Color muted = isDark ? new Color(0.70f, 0.72f, 0.75f) : new Color(0.42f, 0.44f, 0.47f);
            Color accent = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightGreen, new Color(0.24f, 0.67f, 0.56f));

            if (_backdropImage != null) _backdropImage.color = new Color(bg.r, bg.g, bg.b, 0.98f);
            if (_frameBorderImage != null) _frameBorderImage.color = border;
            if (_previewBgImage != null) _previewBgImage.color = bg;
            if (_controlBarBg != null) _controlBarBg.color = surface;
            if (_progressTrackImage != null) _progressTrackImage.color = border;
            if (_progressFillImage != null) _progressFillImage.color = accent;

            if (_titleText != null) _titleText.color = fg;
            if (_subtitleText != null) _subtitleText.color = muted;
            if (_statusText != null) _statusText.color = muted;
            if (_toastText != null) _toastText.color = accent;

            for (int i = 0; i < _sectionLabels.Count; i++)
            {
                if (_sectionLabels[i] != null)
                {
                    _sectionLabels[i].color = muted;
                }
            }

            if (_closeButtonBg != null) _closeButtonBg.color = surface;
            if (_closeButtonLabel != null) _closeButtonLabel.color = fg;

            RefreshSelectionVisuals();
            RefreshActionButtons();
        }

        private void RefreshSelectionVisuals()
        {
            bool isDark = _options.ThemeChoice == ReplayThemeChoice.Dark;
            Theme theme = _themeController?.GetCurrentTheme();
            Color activeBg = isDark ? new Color(0.92f, 0.92f, 0.90f) : new Color(0.18f, 0.20f, 0.23f);
            Color activeFg = isDark ? new Color(0.12f, 0.13f, 0.15f) : new Color(0.97f, 0.97f, 0.96f);
            Color inactiveBg = isDark ? new Color(1f, 1f, 1f, 0.10f) : new Color(0f, 0f, 0f, 0.07f);
            Color inactiveFg = isDark ? new Color(0.86f, 0.87f, 0.89f) : new Color(0.22f, 0.24f, 0.27f);
            _ = theme;

            ApplyPillStates(_speedPills, (int)_options.SpeedPreset, activeBg, activeFg, inactiveBg, inactiveFg);
            ApplyPillStates(_pipPills, (int)_options.PipMode, activeBg, activeFg, inactiveBg, inactiveFg);
            ApplyPillStates(_themePills, (int)_options.ThemeChoice, activeBg, activeFg, inactiveBg, inactiveFg);
        }

        private void ApplyPillStates(List<PillButton> pills, int selectedVal, Color activeBg, Color activeFg, Color inactiveBg, Color inactiveFg)
        {
            for (int i = 0; i < pills.Count; i++)
            {
                PillButton pill = pills[i];
                bool selected = pill.Value == selectedVal;
                pill.Background.color = selected ? activeBg : inactiveBg;
                pill.Label.color = selected ? activeFg : inactiveFg;
                pill.Button.interactable = !_isRendering;
            }
        }

        private void RefreshActionButtons()
        {
            bool isDark = _options.ThemeChoice == ReplayThemeChoice.Dark;
            Theme theme = _themeController?.GetCurrentTheme();
            Color accent = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightGreen, new Color(0.24f, 0.67f, 0.56f));
            Color warn = TryGetThemeColor(theme, ThemedMaterialType.TrafficLightRed, new Color(0.84f, 0.30f, 0.28f));
            Color neutralBg = isDark ? new Color(1f, 1f, 1f, 0.12f) : new Color(0f, 0f, 0f, 0.09f);
            Color neutralFg = isDark ? new Color(0.92f, 0.92f, 0.90f) : new Color(0.18f, 0.20f, 0.23f);

            if (_renderButton != null && _renderButtonLabel != null && _renderButtonBg != null)
            {
                _renderButton.interactable = true;
                if (_isRendering)
                {
                    _renderButtonLabel.text = "Cancel";
                    _renderButtonBg.color = warn;
                    _renderButtonLabel.color = Color.white;
                }
                else if (_settingsDirty)
                {
                    _renderButtonLabel.text = "Render";
                    _renderButtonBg.color = accent;
                    _renderButtonLabel.color = Color.white;
                }
                else
                {
                    _renderButtonLabel.text = "Re-render";
                    _renderButtonBg.color = neutralBg;
                    _renderButtonLabel.color = neutralFg;
                }
            }

            bool canSave = !_isRendering && _currentResult != null && _currentResult.Succeeded && _currentResult.EncodedBytes != null;
            if (_saveButton != null && _saveButtonBg != null && _saveButtonLabel != null)
            {
                _saveButton.interactable = canSave;
                _saveButtonBg.color = canSave && !_settingsDirty ? accent : neutralBg;
                _saveButtonLabel.color = canSave && !_settingsDirty ? Color.white : neutralFg;
            }

            if (_settingsDirty && !_isRendering)
            {
                SetStatus("Options updated — click Render to regenerate timelapse.");
            }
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
                // Theme.GetColor returns Color.magenta when key is absent.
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
}
