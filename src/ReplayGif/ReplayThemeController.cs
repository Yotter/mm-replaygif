using System;
using System.Collections.Generic;
using System.Reflection;
using Factory;
using HarmonyLib;
using Motorways;
using Motorways.Themes;
using Motorways.Views;
using UnityEngine;

namespace ReplayGif
{
    /// <summary>
    /// Temporarily applies Light (Colorful), Dark, or Standard (Maps) theme inside the GIF editor
    /// while respecting the player's Colorblind building color palette if Colorblind mode is enabled,
    /// and cleanly restores the player's original theme upon exit without modifying saved player prefs.
    /// </summary>
    public sealed class ReplayThemeController : IDisposable
    {
        private static readonly MethodInfo ApplyThemeMethod =
            AccessTools.Method(typeof(MotorwaysThemeDatabase), "ApplyTheme", new[] { typeof(Theme), typeof(bool) });

        private static readonly FieldInfo ThemePreferenceField =
            AccessTools.Field(typeof(MotorwaysThemeDatabase), "_themePreference");

        private static readonly FieldInfo CurrentMapDefinitionField =
            AccessTools.Field(typeof(MotorwaysThemeDatabase), "_currentMapDefinition");

        private static readonly FieldInfo BoundRenderersField =
            AccessTools.Field(typeof(ThemeMaterialCollection), "_boundRenderers");

        private static readonly FieldInfo PerGroupRenderersField =
            AccessTools.Field(typeof(PerGroupMaterialBindings), "_renderersWithColors");

        /// <summary>
        /// When non-null, ActivePlayer.IsNightModeEnabled returns this value so vehicle headlights
        /// immediately reflect the editor's Light/Dark/Standard selection without touching player settings.
        /// </summary>
        public static bool? NightModeOverride { get; private set; }

        private readonly IScope _appScope;
        private readonly MotorwaysThemeDatabase _themeDatabase;
        private readonly ActivePlayer _activePlayer;
        private readonly MapDefinition _mapDefinition;

        private readonly MotorwaysThemePreference _originalPreference;
        private readonly MapDefinition _originalMapDefinition;
        private readonly bool _wasColorblindEnabled;

        private Theme _runtimeClonedTheme;
        private bool _disposed;

        public bool IsColorblindActive => _wasColorblindEnabled;
        public ReplayThemeChoice InitialChoice { get; }

        public ReplayThemeController(IScope appScope, MapDefinition mapDefinition)
        {
            _appScope = appScope;
            _mapDefinition = mapDefinition;
            _themeDatabase = appScope.Get<MotorwaysThemeDatabase>();
            _activePlayer = appScope.Get<ActivePlayer>();

            _originalPreference = _themeDatabase != null
                ? _themeDatabase.ThemePreference
                : MotorwaysThemePreference.Colorful;

            _originalMapDefinition = _themeDatabase != null
                ? CurrentMapDefinitionField?.GetValue(_themeDatabase) as MapDefinition
                : null;

            _wasColorblindEnabled =
                (_activePlayer != null && _activePlayer.IsColorblindModeEnabled) ||
                (_themeDatabase != null && _themeDatabase.IsInColorblindMode);

            InitialChoice = ReplayPresetExtensions.FromPreference(_originalPreference);
        }

        public void Apply(ReplayThemeChoice choice)
        {
            if (_disposed || _themeDatabase == null || _mapDefinition == null || _mapDefinition.themes == null)
            {
                return;
            }

            bool isDark = choice == ReplayThemeChoice.Dark;
            NightModeOverride = isDark;

            MotorwaysThemePreference basePref = choice.ToBasePreference();
            int baseIndex = (int)basePref;
            if (baseIndex < 0 || baseIndex >= _mapDefinition.themes.Length)
            {
                baseIndex = 0;
            }

            Theme baseTheme = _mapDefinition.themes[baseIndex];
            if (baseTheme == null)
            {
                Plugin.Log?.LogWarning($"MapDefinition '{_mapDefinition.cityName}' has null theme at index {baseIndex}.");
                return;
            }

            DestroyClonedTheme();
            PruneDestroyedRenderers(_themeDatabase);

            if (_wasColorblindEnabled && ApplyThemeMethod != null)
            {
                // Clone the selected map theme (Light / Dark / Standard) at runtime without mutating
                // any DPC ScriptableObject asset, then replace buildingColorGroups with the player's
                // active colorblind palette (dark-adjusted for Dark theme, colorful-adjusted for Light/Standard).
                Theme themeClone = UnityEngine.Object.Instantiate(baseTheme);
                themeClone.name = baseTheme.name + "_ReplayColorblind";
                ApplyPlayerColorblindBuildings(themeClone, isDark);
                themeClone.Initialize();
                _runtimeClonedTheme = themeClone;

                MotorwaysThemePreference effectivePref = isDark
                    ? MotorwaysThemePreference.DarkColorblind
                    : MotorwaysThemePreference.Colorblind;
                ThemePreferenceField?.SetValue(_themeDatabase, effectivePref);

                ApplyThemeMethod.Invoke(_themeDatabase, new object[] { themeClone, true });
                _themeDatabase.SnapCurrentTransition();
                _themeDatabase.Tick(1f);
            }
            else
            {
                // Ensure the theme database targets the recording's map (critical when rendering
                // outside an active match such as CLI renders from Main Menu, where _currentMapDefinition
                // is still the Menu map whose Dark theme leaves upgrade interaction circles transparent!).
                if (_mapDefinition != null)
                {
                    _themeDatabase.SetCurrentMapDefinition(_mapDefinition, 0f);
                }

                // SavePreference = false, PlayAudio = false so player profile and audio are untouched.
                _themeDatabase.SetThemePreference(basePref, saveThemePreference: false, playAudio: false, forceBlend: false);
                _themeDatabase.UpdateThemeFromCurrentDefinition(true);
                _themeDatabase.SnapCurrentTransition();
                _themeDatabase.Tick(1f);
            }
        }

        /// <summary>
        /// Safely strips any destroyed Unity Renderer entries from ThemeMaterialCollection and
        /// PerGroupMaterialBindings so ThemeDatabase.Tick never hits a NullReferenceException
        /// in Renderer.SetPropertyBlock after releasing an isolated replay city.
        /// </summary>
        public static void PruneDestroyedRenderers(MotorwaysThemeDatabase themeDatabase)
        {
            if (themeDatabase == null)
            {
                return;
            }

            try
            {
                if (themeDatabase.materialCollection != null && BoundRenderersField != null)
                {
                    if (BoundRenderersField.GetValue(themeDatabase.materialCollection) is Dictionary<ThemedMaterialType, List<Renderer>> boundDict)
                    {
                        foreach (List<Renderer> list in boundDict.Values)
                        {
                            if (list == null)
                            {
                                continue;
                            }

                            for (int i = list.Count - 1; i >= 0; i--)
                            {
                                if (list[i] == null)
                                {
                                    list.RemoveAt(i);
                                }
                            }
                        }
                    }
                }

                if (themeDatabase.perGroupMaterials != null && PerGroupRenderersField != null)
                {
                    object dictObj = PerGroupRenderersField.GetValue(themeDatabase.perGroupMaterials);
                    if (dictObj is System.Collections.IDictionary dict)
                    {
                        foreach (object val in dict.Values)
                        {
                            if (val == null)
                            {
                                continue;
                            }

                            FieldInfo boundListField = AccessTools.Field(val.GetType(), "boundRenderers");
                            if (boundListField?.GetValue(val) is List<Renderer> list)
                            {
                                for (int i = list.Count - 1; i >= 0; i--)
                                {
                                    if (list[i] == null)
                                    {
                                        list.RemoveAt(i);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"PruneDestroyedRenderers encountered an exception: {ex.Message}");
            }
        }

        public Theme GetCurrentTheme()
        {
            return _themeDatabase != null ? _themeDatabase.TargetTheme : null;
        }

        private void ApplyPlayerColorblindBuildings(Theme targetTheme, bool isDark)
        {
            if (targetTheme == null || _activePlayer == null || _appScope == null)
            {
                return;
            }

            VisualConstantsData visualConstants = _appScope.Get<VisualConstantsData>();
            List<int> savedIndexes = _activePlayer.MotorwaysExtendedUserProfile?.PlayerColorblindPaletteIndexes;
            if (visualConstants == null || savedIndexes == null)
            {
                return;
            }

            ColorGroup[] palette = isDark
                ? visualConstants.AvailableDarkColorBlindColorGroups
                : visualConstants.AvailableColorfulColorBlindColorGroups;

            if (palette == null || palette.Length == 0 || targetTheme.buildingColorGroups == null)
            {
                return;
            }

            int groupCount = Math.Min(
                MotorwaysThemeDatabase.MAX_THEME_COLOR_GROUPS,
                Math.Min(targetTheme.buildingColorGroups.Count, savedIndexes.Count));

            // Copy list so we don't share the underlying List<ColorGroup> reference with the asset.
            var newGroups = new List<ColorGroup>(targetTheme.buildingColorGroups);
            for (int i = 0; i < groupCount; i++)
            {
                int idx = savedIndexes[i];
                if (idx >= 0 && idx < palette.Length)
                {
                    newGroups[i] = palette[idx];
                }
            }

            targetTheme.buildingColorGroups = newGroups;
        }

        private void DestroyClonedTheme()
        {
            if (_runtimeClonedTheme != null)
            {
                UnityEngine.Object.Destroy(_runtimeClonedTheme);
                _runtimeClonedTheme = null;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            NightModeOverride = null;

            if (_themeDatabase != null)
            {
                try
                {
                    PruneDestroyedRenderers(_themeDatabase);
                    if (_originalMapDefinition != null)
                    {
                        _themeDatabase.SetCurrentMapDefinition(_originalMapDefinition, 0f);
                    }
                    _themeDatabase.SetThemePreference(_originalPreference, saveThemePreference: false, playAudio: false, forceBlend: false);
                    _themeDatabase.UpdateThemeFromCurrentDefinition(true);
                    _themeDatabase.SnapCurrentTransition();
                    _themeDatabase.Tick(1f);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"Failed to restore original theme cleanly: {ex}");
                }
            }

            DestroyClonedTheme();
        }
    }

    [HarmonyPatch(typeof(ActivePlayer), nameof(ActivePlayer.IsNightModeEnabled), MethodType.Getter)]
    internal static class ActivePlayerNightModeOverridePatch
    {
        private static void Postfix(ref bool __result)
        {
            if (ReplayThemeController.NightModeOverride.HasValue)
            {
                __result = ReplayThemeController.NightModeOverride.Value;
            }
        }
    }
}
