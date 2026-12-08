using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace ReplayGif
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.replaygif.minimotorways";
        public const string PluginName = "ReplayGif";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log { get; private set; }
        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll();
            Log.LogInfo(
                $"{PluginName} v{PluginVersion} loaded — command log recorder and Game Over GIF editor active " +
                $"(DebugMode={ModDebugFlags.DebugMode}, FastForwardKey={ModDebugFlags.DebugFastForwardKey}).");

            TestHarness.InitializeIfRequested(this);
        }

        private void Update()
        {
            DebugFastForwardController.Tick();
        }

        private void OnDestroy()
        {
            DebugFastForwardController.Shutdown();
            ReplayGifEditorUI.CloseIfOpen();
            RunRecorder.Clear();
            _harmony?.UnpatchSelf();
        }
    }

    [HarmonyPatch(typeof(ScreenStack), nameof(ScreenStack.Start))]
    internal static class ScreenStackStartSmokeTestPatch
    {
        private const string BannerObjectName = "ReplayGifSmokeTestBanner";

        private static void Postfix(ScreenStack __instance)
        {
            if (__instance?.FadeToBlackCanvas == null)
            {
                if (ModDebugFlags.DebugMode)
                {
                    Plugin.Log?.LogWarning("ScreenStack.Start fired, but FadeToBlackCanvas was null.");
                }
                return;
            }

            Transform existing = __instance.FadeToBlackCanvas.transform.Find(BannerObjectName);
            if (existing != null)
            {
                Object.Destroy(existing.gameObject);
            }

            if (!ModDebugFlags.DebugMode)
            {
                return;
            }

            GameObject bannerObj = new GameObject(BannerObjectName);
            bannerObj.transform.SetParent(__instance.FadeToBlackCanvas.transform, false);

            TextMeshProUGUI label = bannerObj.AddComponent<TextMeshProUGUI>();
            label.SetText("REPLAYGIF MOD LOADED - DEBUG ON", true);
            label.fontSize = 32f;
            label.fontStyle = FontStyles.Bold;
            label.color = Color.magenta;
            label.raycastTarget = false;

            RectTransform rect = label.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = new Vector2(900f, 60f);
            rect.anchoredPosition = new Vector2(24f, -24f);

            Plugin.Log?.LogInfo("Smoke-test banner attached to FadeToBlackCanvas.");
        }
    }
}
