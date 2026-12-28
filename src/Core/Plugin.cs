using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using CUCoreLib.Registries;
using HarmonyLib;

namespace CUCharacterLib
{
    [BepInPlugin(Guid, "CUCharacterLib", Version)]
    [BepInDependency("net.cucorelib", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("CasualtiesMP", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class CharacterLibPlugin : BaseUnityPlugin
    {
        public const string Guid = "net.cucharacterlib";
        public const string Version = "0.5.0";

        internal static ManualLogSource Log;
        internal static CharacterLibPlugin Instance;

        internal static ConfigEntry<bool> MenuShowPanel;
        internal static ConfigEntry<float> MenuPanelAnchorX;
        internal static ConfigEntry<float> MenuPanelAnchorY;
        internal static ConfigEntry<bool> DebugLogMenuLayout;

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            MenuShowPanel = Config.Bind("Menu", "ShowPanel", true,
                "在角色选择界面右侧显示自定义角色选择面板。");
            MenuPanelAnchorX = Config.Bind("Menu", "PanelAnchorX", 0.665f,
                "自定义角色面板的水平锚点（0=最左，1=最右），下次进入角色选择界面生效。");
            MenuPanelAnchorY = Config.Bind("Menu", "PanelAnchorY", 0.72f,
                "自定义角色面板的垂直锚点（0=最下，1=最上），下次进入角色选择界面生效。");
            DebugLogMenuLayout = Config.Bind("Debug", "LogMenuLayout", false,
                "把 CharSelect 层级写入 BepInEx 日志，便于调整界面位置。");

            try
            {
                CharacterModules.Register(new CharacterPresentationModule());
                _harmony = new Harmony(Guid);
                _harmony.PatchAll(typeof(CharacterLibPlugin).Assembly);
                SaveRegistry.RegisterBodyProvider(Guid + ".character.v1", new CharacterSaveProvider());
                try { SaveRegistry.RegisterItemProvider(Guid + ".bound.v1", new BoundItemSaveProvider()); }
                catch (Exception ex) { Log.LogWarning("[CUCharacterLib] item binding save registration failed: " + ex.Message); }
                TogetherCompat.Install(_harmony);
                CclMpSaveFix.Install();
                CharacterSaveCompat.Install(_harmony);
                try { BoundItemMultiplayer.Install(_harmony); }
                catch (Exception ex) { Log.LogWarning("[CUCharacterLib] Together item guard installation failed: " + ex.Message); }
                CharacterCorpseGuard.Install(_harmony);
                CharacterDamage.Install(_harmony);
                CharacterNetwork.Initialize();
                CharacterAuthority.Initialize();
                CharacterStates.Initialize();
                CharacterDefinitionSync.Initialize();

                Log.LogInfo("CUCharacterLib " + Version + " ready (CCL-based, DDEN L1 bridge available), API v" +
                            CharacterRegistry.ApiVersion + ".");
            }
            catch (Exception ex)
            {
                Log.LogError("CUCharacterLib initialization failed: " + ex);
            }
        }

        private void Start()
        {
            if (_harmony != null)
            {
                TogetherCompat.Install(_harmony);
                CclMpSaveFix.Install();
                CharacterSaveCompat.Install(_harmony);
                CharacterChip.Install(_harmony);
            }
            if (_harmony != null && Config.Bind("Compatibility", "RaceFramework064Menu", false,
                "实验性选角兼容，仅适用于 RaceFramework 0.6.4。重启后生效。").Value)
                RaceFrameworkMenu.Install(_harmony);
        }

        private void Update()
        {
            CharacterNetwork.Tick();
            CharacterLoadout.Tick();
            CharacterAbilities.Tick();
            CharacterBoundItems.Tick();
        }

        private void LateUpdate()
        {
            // Late frame: after game/update changes, enforce the generic mood profile (authority) and floor (all peers).
            CharacterVisuals.Tick();
            CharacterAbilities.LateTick();
            CharacterChip.RefreshHud();
            CharacterMedical.Tick();
            CharacterMood.Enforce();
        }

        private void OnDestroy()
        {
            CharacterAbilities.Shutdown();
            CharacterModules.Reset();
            CharacterVisuals.Reset();
            CharacterMedical.Reset();
            try
            {
                CclMpSaveFix.Uninstall();
                _harmony?.UnpatchSelf();
                CharacterChip.RestoreHud();
            }
            catch
            {
                // ignore unload errors
            }
        }
    }
}
