using System;
using System.IO;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CUCharacterLib
{
    /// <summary>
    /// Together 5.5.8 / 5.5.9 / 5.5.11+ flat/multi-slot MP saves write per-player bodies through
    /// Together.SavesystemPatch.WriteSaveForBody (5.5.11+) or WriteBodyFile (5.5.8/5.5.9).
    /// This compatibility layer delegates all Together reflection to TogetherCompat, works alongside
    /// CclMpSaveFix (idempotently skipping duplicate writes when CCL already persisted the payload),
    /// and restores/clears character identity on load.
    /// </summary>
    internal static partial class CharacterSaveCompat
    {
        private const string ProviderKey = CharacterLibPlugin.Guid + ".character.v1";
        private static readonly CharacterSaveProvider Provider = new CharacterSaveProvider();
        private static readonly JsonSerializerSettings AsciiSafeJson = new JsonSerializerSettings
        {
            StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,
            Formatting = Formatting.None
        };

        private static bool _installed;
        private static bool _tryLoadPatched;
        private static bool _writeHookPatched;
        private static bool _reconnectInstalled;
        private static bool _charSelectHooksPatched;
        private static bool _speciesRebuildHooksPatched;
        private static bool _skinGuardPatched;

        [ThreadStatic]
        private static bool _reapplyingSkin;

        internal static void Install(Harmony harmony)
        {
            if (harmony == null) return;
            try
            {
                TogetherCompat.Install(harmony);
                if (!TogetherCompat.IsLoaded)
                {
                    Log("Together not loaded yet; flat-slot save compat deferred.");
                    return;
                }

                if (!_reconnectInstalled)
                {
                    try { _reconnectInstalled = InstallReconnect(harmony); }
                    catch (Exception ex) { Warn("reconnect integration failed: " + ex.GetBaseException().Message); }
                }

                if (!_charSelectHooksPatched)
                {
                    var afterEnterWait = typeof(CharacterSaveCompat).GetMethod(nameof(AfterTogetherCharSelectOpened),
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    _charSelectHooksPatched = TogetherCompat.TryInstallCharSelectHooks(harmony, afterEnterWait);
                }

                if (!_speciesRebuildHooksPatched)
                {
                    var afterRebuild = typeof(CharacterSaveCompat).GetMethod(nameof(AfterTogetherSpeciesRebuilt),
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    _speciesRebuildHooksPatched = TogetherCompat.TryInstallSpeciesRebuildHooks(harmony, afterRebuild, afterRebuild);
                }

                if (!_skinGuardPatched)
                {
                    var afterReset = typeof(CharacterSaveCompat).GetMethod(nameof(AfterTogetherBodySkinReset),
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    var afterAnySkin = typeof(CharacterSaveCompat).GetMethod(nameof(AfterTogetherAnySkinApplied),
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    _skinGuardPatched = TogetherCompat.TryInstallSkinGuardHooks(harmony, afterReset, afterAnySkin);
                }

                if (!_writeHookPatched)
                {
                    var postfix = typeof(CharacterSaveCompat).GetMethod(nameof(AfterWriteBodyFile),
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    _writeHookPatched = TogetherCompat.TryInstallBodyWriteHook(harmony, postfix);
                }

                if (!_tryLoadPatched)
                {
                    var tryLoadGame = typeof(SaveSystem).GetMethod("TryLoadGame",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                        null, Type.EmptyTypes, null);
                    if (tryLoadGame != null)
                    {
                        var hm = new HarmonyMethod(typeof(CharacterSaveCompat), nameof(AfterTryLoadGame))
                        {
                            after = new[] { "CasualtiesMP", "net.cucorelib" },
                            priority = Priority.Low
                        };
                        harmony.Patch(tryLoadGame, postfix: hm);
                        _tryLoadPatched = true;
                    }
                }

                _installed = _writeHookPatched && _tryLoadPatched;
                Log("flat-slot save compat status (" + TogetherCompat.GetDiagnosticsSummary() +
                    ", writeHook=" + _writeHookPatched +
                    ", tryLoadGame=" + _tryLoadPatched +
                    ", cclSaveFix=" + CclMpSaveFix.State +
                    (string.IsNullOrEmpty(CclMpSaveFix.ActiveOwner) ? "" : ":" + CclMpSaveFix.ActiveOwner) + ").");
            }
            catch (Exception ex)
            {
                Warn("save compat install failed: " + ex);
            }
        }

        internal static bool IsLoadingPlayer => TogetherCompat.IsLoadingPlayer;

        private static bool IsFlatSlotActive() => TogetherCompat.IsFlatSlotActive;

        // Positional parameters (__0, __1) stay compatible across Together 5.5.8/5.5.9 (dest, body)
        // and Together 5.5.11+ (saveSvFilePath, body).
        private static void AfterWriteBodyFile(string __0, Body __1)
        {
            string dest = __0;
            Body body = __1;
            if (body == null || string.IsNullOrEmpty(dest) || !File.Exists(dest) || !TogetherCompat.IsRunning) return;
            try
            {
                JToken payload = Provider.Capture(body);

                var root = JObject.Parse(SaveSystem.Unzip(File.ReadAllBytes(dest)));
                var cu = root["CUCoreLib"] as JObject;
                var cuBody = cu != null ? cu["body"] as JObject : null;
                bool changed = false;

                if (payload != null && payload.Type != JTokenType.Null)
                {
                    if (cu == null)
                    {
                        cu = new JObject { ["version"] = 1 };
                        root["CUCoreLib"] = cu;
                    }
                    if (cuBody == null)
                    {
                        cuBody = new JObject();
                        cu["body"] = cuBody;
                    }
                    var wrapped = new JObject
                    {
                        ["version"] = Provider.GetVersion(),
                        ["payload"] = payload
                    };
                    if (JToken.DeepEquals(cuBody[ProviderKey], wrapped)) return;
                    cuBody[ProviderKey] = wrapped;
                    changed = true;
                }
                else if (cuBody != null && cuBody[ProviderKey] != null)
                {
                    cuBody.Remove(ProviderKey);
                    changed = true;
                }

                if (changed)
                {
                    // Keep Together's valid file intact if serialization, compression or writing fails.
                    string temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        string json = JsonConvert.SerializeObject(root, AsciiSafeJson);
                        File.WriteAllBytes(temp, SaveSystem.Zip(json));
                        try
                        {
                            File.Replace(temp, dest, null);
                        }
                        catch (Exception replaceEx) when (replaceEx is IOException || replaceEx is PlatformNotSupportedException)
                        {
                            File.Copy(temp, dest, overwrite: true);
                        }
                    }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                    Log("updated character payload in Together player save.");
                }
            }
            catch (Exception ex)
            {
                Warn("AfterWriteBodyFile failed: " + ex.Message);
            }
        }

        private static void AfterTryLoadGame()
        {
            try
            {
                if (!SaveSystem.loadedRun || !TogetherCompat.IsRunning) return;

                string path = TogetherCompat.CurrentLoadingFile;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

                Body body = PlayerCamera.main != null ? PlayerCamera.main.body : null;
                if (body == null) return;

                // The same Body can be reused across slots. Identity alone does not prove state was loaded.
                var root = JObject.Parse(SaveSystem.Unzip(File.ReadAllBytes(path)));
                var cu = root["CUCoreLib"] as JObject;
                var cuBody = cu != null ? cu["body"] as JObject : null;
                var wrapped = cuBody != null ? cuBody[ProviderKey] as JObject : null;
                if (wrapped == null)
                {
                    CharacterSaveProvider.ForgetMissing(body);
                    ForgetParkedBody(body);
                    // Matching skills are not evidence of a saved character selection.
                    if (CharacterRuntime.TryGetId(body, out _)) CharacterRuntime.Clear(body);
                    if (CharacterSaveProvider.IsLocalBody(body)) CharacterSession.Clear();
                    CharacterNetwork.NotifyBodyRestored(body);
                    return;
                }

                JToken payload = wrapped["payload"];
                if (payload == null || payload.Type == JTokenType.Null) return;
                int version = wrapped.Value<int?>("version") ?? 0;

                string id = payload.Type == JTokenType.Object ? payload.Value<string>("id") :
                    payload.Type == JTokenType.String ? payload.Value<string>() : null;
                if (string.IsNullOrEmpty(id))
                {
                    Warn("flat-slot save contains a character payload without an id.");
                    return;
                }

                if (CharacterRuntime.TryGetId(body, out var existingId) &&
                    string.Equals(existingId, id, StringComparison.OrdinalIgnoreCase) &&
                    CharacterIdentity.TryGetActive(body, out var loaded) && loaded.RestoredFromSave &&
                    ((payload as JObject)?["instanceId"] == null || loaded.InstanceId == payload.Value<string>("instanceId")) &&
                    JToken.DeepEquals(CharacterStates.CaptureForSave(body), (payload as JObject)?["states"] as JObject))
                {
                    // CCL's own SaveCoordinator (via CclMpSaveFix) already restored it; still tell the network layer.
                    CharacterNetwork.NotifyBodyRestored(body);
                    return;
                }

                Provider.Restore(body, payload, version, null);
            }
            catch (Exception ex)
            {
                Warn("AfterTryLoadGame failed: " + ex.Message);
            }
        }

        private static void AfterTogetherCharSelectOpened()
        {
            try { CharacterMenu.OnTogetherCharSelectOpened(); }
            catch (Exception ex) { Warn("AfterTogetherCharSelectOpened failed: " + ex.GetBaseException().Message); }
        }

        private static void AfterTogetherSpeciesRebuilt()
        {
            try { CharacterNetwork.OnTogetherSpeciesRebuilt(); }
            catch (Exception ex) { Warn("AfterTogetherSpeciesRebuilt failed: " + ex.GetBaseException().Message); }
        }

        private static void AfterTogetherBodySkinReset(Body __0)
        {
            if (_reapplyingSkin || __0 == null) return;
            _reapplyingSkin = true;
            try { CharacterRuntime.ReapplyAppearance(__0); }
            catch (Exception ex) { Warn("AfterTogetherBodySkinReset failed: " + ex.GetBaseException().Message); }
            finally { _reapplyingSkin = false; }
        }

        private static void AfterTogetherAnySkinApplied()
        {
            if (_reapplyingSkin) return;
            _reapplyingSkin = true;
            try { CharacterRuntime.ReapplyAllActiveAppearances(); }
            catch (Exception ex) { Warn("AfterTogetherAnySkinApplied failed: " + ex.GetBaseException().Message); }
            finally { _reapplyingSkin = false; }
        }

        private static void Log(string message)
        {
            CharacterLibPlugin.Log?.LogInfo("[CUCharacterLib][SaveCompat] " + message);
        }

        private static void Warn(string message)
        {
            CharacterLibPlugin.Log?.LogWarning("[CUCharacterLib][SaveCompat] " + message);
        }
    }
}
