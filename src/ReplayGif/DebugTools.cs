using System;
using Factory;
using HarmonyLib;
using Motorways;
using Motorways.Leaderboards;
using Motorways.Leaderboards.Backends;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ReplayGif
{
    /// <summary>
    /// Central development/testing switch. Flipping DebugMode to false disables all
    /// dev-only tools (10x fast-forward, leaderboard submission suppression, and local
    /// stat/achievement recording suppression) from a single place.
    /// </summary>
    public static class ModDebugFlags
    {
        /// <summary>
        /// Single master toggle for all development/testing features:
        /// - F6 10x debug fast-forward
        /// - Suppressing all leaderboard score uploads and offline queues
        /// - Suppressing persistent local stat &amp; achievement recording (while leaving
        ///   current-run Game Over / Photo Mode / Replay stats intact)
        /// </summary>
        public static bool DebugMode = false;

        public static KeyCode DebugFastForwardKey = KeyCode.F6;
        public static KeyCode DebugSaveFixtureKey = KeyCode.F7;
        public static float DebugFastForwardMultiplier = 10f;
    }

    /// <summary>
    /// Debug-only in-game fast-forward controller (F6 toggles 10x speed via MotorwaysGame.DebugTimescale)
    /// with a loud, unmistakable on-screen banner while active. Automatically turns off on Game Over,
    /// menu exit, or when opening the Replay GIF editor.
    /// </summary>
    internal static class DebugFastForwardController
    {
        private const string BannerObjectName = "ReplayGifDebugFastForwardBanner";

        private static bool _fastForwardEnabled;
        private static MotorwaysGame _boostedGame;

        private static GameObject _bannerObj;
        private static Image _bannerBg;
        private static TextMeshProUGUI _bannerText;

        public static bool IsFastForwardActive => _fastForwardEnabled;

        public static void Tick()
        {
            if (!ModDebugFlags.DebugMode)
            {
                if (_fastForwardEnabled)
                {
                    SetFastForward(false, null);
                }

                return;
            }

            if (Input.GetKeyDown(ModDebugFlags.DebugSaveFixtureKey) && RunRecorder.HasValidRecording)
            {
                SaveCurrentRecordingAsFixture();
            }

            MotorwaysGame activePlayableGame = FindActivePlayableGame();

            if (Input.GetKeyDown(ModDebugFlags.DebugFastForwardKey))
            {
                if (activePlayableGame != null)
                {
                    SetFastForward(!_fastForwardEnabled, activePlayableGame);
                }
                else if (_fastForwardEnabled)
                {
                    SetFastForward(false, null);
                }
            }

            if (_fastForwardEnabled)
            {
                // Auto-disable cleanly if the run ended, player left InGame, or entered the Replay editor.
                if (activePlayableGame == null || activePlayableGame.HasGameEnded || ReplayGifEditorUI.ActiveInstance != null)
                {
                    SetFastForward(false, null);
                    return;
                }

                if (!ReferenceEquals(_boostedGame, activePlayableGame))
                {
                    RestoreGameTimescale(_boostedGame);
                    _boostedGame = activePlayableGame;
                }

                if (!Mathf.Approximately(_boostedGame.DebugTimescale, ModDebugFlags.DebugFastForwardMultiplier))
                {
                    _boostedGame.DebugTimescale = ModDebugFlags.DebugFastForwardMultiplier;
                }

                UpdateBannerVisuals();
            }
        }

        public static void ForceDisable()
        {
            SetFastForward(false, null);
        }

        private static void SaveCurrentRecordingAsFixture()
        {
            try
            {
                RunRecording rec = RunRecorder.CurrentRecording;
                if (rec == null || !rec.HasValidReplayData)
                {
                    return;
                }

                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    "Mini Motorways",
                    "ReplayFixtures");
                string filename = $"{rec.CityName}_{DateTime.Now:yyyyMMdd_HHmmss}.mmreplay";
                string fullPath = System.IO.Path.Combine(dir, filename);

                var meta = new RunFixtureMetadata
                {
                    Source = "human-recorded",
                    FinalDay = Motorways.Models.ClockModel.SecondsToDays(rec.FinalSimTime),
                    ReachedGameOver = rec.IsFinalized
                };
                ReplayFixtureIO.Save(fullPath, rec, meta);
                Plugin.Log?.LogInfo($"Saved current run recording fixture -> '{fullPath}' ({rec.Commands.Count} commands).");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"Failed to save run fixture on {ModDebugFlags.DebugSaveFixtureKey}: {ex.Message}");
            }
        }

        public static void Shutdown()
        {
            SetFastForward(false, null);
            if (_bannerObj != null)
            {
                UnityEngine.Object.Destroy(_bannerObj);
                _bannerObj = null;
                _bannerBg = null;
                _bannerText = null;
            }
        }

        private static void SetFastForward(bool enabled, MotorwaysGame targetGame)
        {
            _fastForwardEnabled = enabled;

            if (!enabled)
            {
                RestoreGameTimescale(_boostedGame);
                _boostedGame = null;
                if (_bannerObj != null)
                {
                    _bannerObj.SetActive(false);
                }

                Plugin.Log?.LogInfo("Debug fast-forward DISABLED (1x normal speed restored).");
                return;
            }

            if (_boostedGame != null && !ReferenceEquals(_boostedGame, targetGame))
            {
                RestoreGameTimescale(_boostedGame);
            }

            _boostedGame = targetGame;
            if (_boostedGame != null)
            {
                _boostedGame.DebugTimescale = ModDebugFlags.DebugFastForwardMultiplier;
            }

            EnsureBannerCreated();
            if (_bannerObj != null)
            {
                _bannerObj.SetActive(true);
            }

            Plugin.Log?.LogInfo($"Debug fast-forward ENABLED ({ModDebugFlags.DebugFastForwardMultiplier:F0}x speed, toggle with {ModDebugFlags.DebugFastForwardKey}).");
        }

        private static void RestoreGameTimescale(MotorwaysGame game)
        {
            if (game != null)
            {
                try
                {
                    game.DebugTimescale = 1f;
                }
                catch
                {
                    // Ignore if game was already released.
                }
            }
        }

        private static MotorwaysGame FindActivePlayableGame()
        {
            if (ReplayEngine.IsReplaying || ReplayGifEditorUI.ActiveInstance != null)
            {
                return null;
            }

            try
            {
                AppRuntime runtime = UnityEngine.Object.FindObjectOfType<AppRuntime>();
                IScope appScope = runtime?.App?.Scope;
                if (appScope == null)
                {
                    return null;
                }

                ScreenStack stack = appScope.Get<ScreenStack>();
                if (stack == null)
                {
                    return null;
                }

                // Only allow fast-forward while actively on the InGame screen (never on GameOver, Pause, Menu).
                if (!stack.IsInGame())
                {
                    return null;
                }

                MotorwaysGame game = stack.GetGameIfInGame() as MotorwaysGame;
                if (game == null || game.HasGameEnded)
                {
                    return null;
                }

                if (game.StartedWithGameMode == GameMode.Background || game.StartedWithGameMode == GameMode.Movie)
                {
                    return null;
                }

                return game;
            }
            catch
            {
                return null;
            }
        }

        private static void EnsureBannerCreated()
        {
            if (_bannerObj != null)
            {
                return;
            }

            AppRuntime runtime = UnityEngine.Object.FindObjectOfType<AppRuntime>();
            ScreenStack stack = runtime?.App?.Scope?.Get<ScreenStack>();
            Canvas hostCanvas = stack?.FadeToBlackCanvas;
            if (hostCanvas == null)
            {
                return;
            }

            Transform existing = hostCanvas.transform.Find(BannerObjectName);
            if (existing != null)
            {
                UnityEngine.Object.Destroy(existing.gameObject);
            }

            _bannerObj = new GameObject(BannerObjectName);
            _bannerObj.transform.SetParent(hostCanvas.transform, false);

            RectTransform rt = _bannerObj.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.sizeDelta = new Vector2(680f, 52f);
            rt.anchoredPosition = new Vector2(0f, -18f);

            _bannerBg = _bannerObj.AddComponent<Image>();
            _bannerBg.color = new Color(0.90f, 0.18f, 0.14f, 0.94f);
            _bannerBg.raycastTarget = false;

            GameObject textObj = new GameObject("Label");
            textObj.transform.SetParent(_bannerObj.transform, false);
            RectTransform textRt = textObj.AddComponent<RectTransform>();
            textRt.anchorMin = Vector2.zero;
            textRt.anchorMax = Vector2.one;
            textRt.offsetMin = new Vector2(14f, 4f);
            textRt.offsetMax = new Vector2(-14f, -4f);

            _bannerText = textObj.AddComponent<TextMeshProUGUI>();
            TMP_Text anyTmp = UnityEngine.Object.FindObjectOfType<TMP_Text>();
            if (anyTmp != null && anyTmp.font != null)
            {
                _bannerText.font = anyTmp.font;
            }

            _bannerText.SetText($"DEBUG SPEED: {ModDebugFlags.DebugFastForwardMultiplier:F0}x ACTIVE  (PRESS {ModDebugFlags.DebugFastForwardKey} TO STOP)", true);
            _bannerText.fontSize = 22f;
            _bannerText.fontStyle = FontStyles.Bold;
            _bannerText.alignment = TextAlignmentOptions.Center;
            _bannerText.color = Color.white;
            _bannerText.raycastTarget = false;
        }

        private static void UpdateBannerVisuals()
        {
            if (_bannerBg == null)
            {
                EnsureBannerCreated();
            }

            if (_bannerBg != null)
            {
                // Subtle unmistakable pulse between crimson red and bright amber-orange so the user
                // can never forget debug 10x speed is active.
                float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 6f);
                _bannerBg.color = Color.Lerp(
                    new Color(0.86f, 0.14f, 0.12f, 0.94f),
                    new Color(0.96f, 0.42f, 0.10f, 0.96f),
                    pulse);
            }
        }
    }

    // Automatically turn off debug fast-forward on Game End so Game Over animations stay normal speed.
    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.OnGameEnd))]
    internal static class DebugFastForwardGameEndResetPatch
    {
        private static void Prefix(MotorwaysGame __instance)
        {
            if (!ReferenceEquals(__instance, ReplayEngine.ActiveReplayGame) && DebugFastForwardController.IsFastForwardActive)
            {
                DebugFastForwardController.ForceDisable();
            }
        }
    }

    // =========================================================================
    // Persistent stat & achievement suppression patches (controlled by DebugMode)
    // Current-run displays (Game Over, Photo Mode, ReplayGif) read live simulation
    // models (ScoreModel, ClockModel, UpgradeDatabaseModel) and remain unaffected.
    // =========================================================================

    [HarmonyPatch(typeof(GameRules), nameof(GameRules.RecordsGameStatistics))]
    internal static class BlockGameRulesRecordsStatsPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), nameof(MotorwaysGame.RecordGameStatistics))]
    internal static class BlockMotorwaysGameRecordStatsPatch
    {
        private static bool Prefix(GameEndReason? gameEndReason)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo(
                $"Blocked MotorwaysGame.RecordGameStatistics(reason={gameEndReason}) [DebugMode=true].");
            return false;
        }
    }

    [HarmonyPatch(typeof(ActivePlayer), nameof(ActivePlayer.RecordGameStatistics))]
    internal static class BlockActivePlayerRecordStatsPatch
    {
        private static bool Prefix()
        {
            return !ModDebugFlags.DebugMode;
        }
    }

    [HarmonyPatch(typeof(SteamworksApi), nameof(SteamworksApi.CompleteAchievement))]
    internal static class BlockSteamworksCompleteAchievementPatch
    {
        private static bool Prefix(string name, ref bool __result)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo($"Blocked SteamworksApi.CompleteAchievement({name}) [DebugMode=true].");
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(SteamworksApi), nameof(SteamworksApi.IncrementStatistic))]
    internal static class BlockSteamworksIncrementStatisticPatch
    {
        private static bool Prefix(string statisticId, int amount, ref bool __result)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo($"Blocked SteamworksApi.IncrementStatistic({statisticId}, {amount}) [DebugMode=true].");
            __result = false;
            return false;
        }
    }

    // =========================================================================
    // Leaderboard submission suppression patches (controlled by DebugMode)
    // =========================================================================

    [HarmonyPatch(typeof(LeaderboardService), nameof(LeaderboardService.SubmitScore))]
    internal static class BlockLeaderboardServiceSubmitPatch
    {
        private static bool Prefix(LeaderboardId leaderboardId, int score, LeaderboardScoreState scoreState)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo(
                $"Blocked LeaderboardService.SubmitScore({leaderboardId}, score={score}, state={scoreState}) [DebugMode=true].");
            return false;
        }
    }

    [HarmonyPatch(typeof(SteamworksLeaderboardBackend), nameof(SteamworksLeaderboardBackend.SubmitScore))]
    internal static class BlockSteamworksBackendSubmitPatch
    {
        private static bool Prefix(LeaderboardId leaderboardId, int score, LeaderboardScoreState scoreState, SubmitScoreRequestCompleted submitScoreRequestCompleted)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo(
                $"Blocked SteamworksLeaderboardBackend.SubmitScore({leaderboardId}, score={score}, state={scoreState}) [DebugMode=true].");
            submitScoreRequestCompleted?.Invoke(false);
            return false;
        }
    }

    [HarmonyPatch(typeof(SteamworksApi), nameof(SteamworksApi.SubmitScore))]
    internal static class BlockSteamworksApiSubmitPatch
    {
        private static bool Prefix(LeaderboardId leaderboardId, string leaderboardName, int score, LeaderboardScoreState scoreState, SubmitScoreRequestCompleted onCompleted)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo(
                $"Blocked SteamworksApi.SubmitScore({leaderboardName}, score={score}, state={scoreState}) [DebugMode=true].");
            onCompleted?.Invoke(false);
            return false;
        }
    }

    [HarmonyPatch(typeof(MotorwaysExtendedUserProfile), nameof(MotorwaysExtendedUserProfile.LogUnsubmittedScore))]
    internal static class BlockOfflineUnsubmittedScoreQueuePatch
    {
        private static bool Prefix(LeaderboardId leaderboardId, int scoreToSubmitLater, LeaderboardScoreState state)
        {
            if (!ModDebugFlags.DebugMode)
            {
                return true;
            }

            Plugin.Log?.LogInfo(
                $"Blocked LogUnsubmittedScore({leaderboardId}, score={scoreToSubmitLater}, state={state}) [DebugMode=true].");
            return false;
        }
    }

    [HarmonyPatch(typeof(MotorwaysGame), "UpdateLeaderboardIfRequired")]
    internal static class BlockGameEndLeaderboardUpdatePatch
    {
        private static bool Prefix()
        {
            return !ModDebugFlags.DebugMode;
        }
    }
}
