using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace CUCharacterLib
{
    /// <summary>
    /// Dynamic multiplayer save fix for CUCoreLib 1.2.x under Together 5.5.8+ / 5.5.11+.
    /// Patches SaveCoordinator.TryGetSavePath so CCL resolves Together's active per-player
    /// save file with KrokMpSaveScope.Player. Automatically yields if CCL natively supports
    /// the path or if any external mod patches CCL's save coordinator methods.
    /// Coordinates ownership with DDEN.Shared via AppDomain shared registry.
    /// </summary>
    internal static class CclMpSaveFix
    {
        private const string OwnerName = "CUCharacterLib";
        private const string HarmonyId = "net.cucharacterlib.cclsavefix";
        private const int Revision = 1;
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        private const string KeyOwner = "cclSaveFix.owner";
        private const string KeyRevision = "cclSaveFix.revision";
        private const string KeyHarmonyId = "cclSaveFix.harmonyId";
        private const string KeyUnpatch = "cclSaveFix.unpatch";
        private const string KeyState = "cclSaveFix.state";
        private const string KeyNote = "cclSaveFix.note";
        private const string KeyOverride = "cclSaveFix.mpfixOverride";

        private static readonly HashSet<string> KnownOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "net.cucorelib",
            "net.cucharacterlib.cclsavefix",
            "com.dden.shared.cclsavefix"
        };

        private static readonly object LockObj = new object();
        private static Harmony _harmony;
        private static bool _ownsPatch;
        private static MethodInfo _tryGetSavePathMethod;
        private static MethodInfo _embedMethod;
        private static MethodInfo _prepareRestoreMethod;
        private static MethodInfo _getScopeMethod;
        private static object _playerScopeValue;
        private static object _sharedScopeValue;
        private static int _nextExternalCheckTick;
        private static bool _externalConflictCached;
        private static string _externalConflictOwners = string.Empty;

        internal static string State { get; private set; } = "unavailable";
        internal static string Note { get; private set; } = string.Empty;

        internal static string ActiveOwner
        {
            get
            {
                var reg = TogetherCompat.GetSharedRegistry();
                return reg.TryGetValue(KeyOwner, out var owner) ? owner as string : null;
            }
        }

        internal static bool IsEffectivelyActive => string.Equals(State, "active", StringComparison.Ordinal);

        internal static void Install()
        {
            lock (LockObj)
            {
                if (!TogetherCompat.IsLoaded)
                {
                    SetStatus("unavailable", "Together 未加载", publish: false);
                    return;
                }

                var reg = TogetherCompat.GetSharedRegistry();
                if (reg.TryGetValue(KeyOwner, out var existingOwnerObj) &&
                    existingOwnerObj is string existingOwner &&
                    !string.Equals(existingOwner, OwnerName, StringComparison.Ordinal))
                {
                    int existingRev = reg.TryGetValue(KeyRevision, out var revObj) && revObj is int r ? r : 0;
                    if (existingRev >= Revision)
                    {
                        SetStatus(
                            reg.TryGetValue(KeyState, out var s) ? s as string ?? "active" : "active",
                            "由 " + existingOwner + " 托管",
                            publish: false);
                        return;
                    }
                    if (reg.TryGetValue(KeyUnpatch, out var unpatchObj) && unpatchObj is Action unpatchOld)
                    {
                        try { unpatchOld(); }
                        catch { }
                    }
                }

                if (_ownsPatch) return;

                if (!ResolveCclTargets())
                {
                    SetStatus("unavailable", "未找到 CCL SaveCoordinator.TryGetSavePath", publish: true);
                    return;
                }

                if (CheckExternalConflict(force: true, out var conflictOwners))
                {
                    SetStatus("yielded_external", "外部补丁接管：" + conflictOwners, publish: true);
                    Log("yielded CCL MP save fix to external patch owner(s): " + conflictOwners);
                    return;
                }

                try
                {
                    _harmony = new Harmony(HarmonyId);
                    _harmony.Patch(_tryGetSavePathMethod,
                        postfix: new HarmonyMethod(typeof(CclMpSaveFix), nameof(AfterTryGetSavePath)));
                    _ownsPatch = true;
                    reg[KeyOwner] = OwnerName;
                    reg[KeyRevision] = Revision;
                    reg[KeyHarmonyId] = HarmonyId;
                    reg[KeyUnpatch] = (Action)Uninstall;
                    SetStatus(IsEnabledByPolicy() ? "active" : "disabled",
                        IsEnabledByPolicy() ? "已启用（" + OwnerName + "）" : "已由配置关闭",
                        publish: true);
                    Log("installed dynamic CCL MP save fix (owner=" + OwnerName + ", rev=" + Revision + ").");
                }
                catch (Exception ex)
                {
                    SetStatus("failed", ex.GetBaseException().Message, publish: true);
                    Warn("failed to install CCL MP save fix: " + ex.GetBaseException().Message);
                }
            }
        }

        internal static void Uninstall()
        {
            lock (LockObj)
            {
                if (!_ownsPatch) return;
                try { _harmony?.UnpatchSelf(); }
                catch { }
                _harmony = null;
                _ownsPatch = false;
                var reg = TogetherCompat.GetSharedRegistry();
                if (reg.TryGetValue(KeyOwner, out var owner) && string.Equals(owner as string, OwnerName, StringComparison.Ordinal))
                {
                    reg.TryRemove(KeyOwner, out _);
                    reg.TryRemove(KeyRevision, out _);
                    reg.TryRemove(KeyHarmonyId, out _);
                    reg.TryRemove(KeyUnpatch, out _);
                }
            }
        }

        private static bool ResolveCclTargets()
        {
            try
            {
                var cclAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "CUCoreLib", StringComparison.OrdinalIgnoreCase));
                if (cclAsm == null) return false;

                var coordType = cclAsm.GetType("CUCoreLib.Saving.SaveCoordinator", false);
                if (coordType == null) return false;

                _tryGetSavePathMethod = coordType.GetMethods(All).FirstOrDefault(m =>
                {
                    if (m.Name != "TryGetSavePath" || !m.IsStatic || m.ReturnType != typeof(bool)) return false;
                    var p = m.GetParameters();
                    return p.Length == 3 &&
                        p[0].ParameterType == typeof(bool) &&
                        p[1].IsOut && p[1].ParameterType.IsByRef && p[1].ParameterType.GetElementType().IsEnum &&
                        p[2].IsOut && p[2].ParameterType.IsByRef && p[2].ParameterType.GetElementType() == typeof(string);
                });
                if (_tryGetSavePathMethod == null) return false;

                var scopeEnumType = _tryGetSavePathMethod.GetParameters()[1].ParameterType.GetElementType();
                _playerScopeValue = Enum.Parse(scopeEnumType, "Player");
                _sharedScopeValue = Enum.Parse(scopeEnumType, "Shared");

                _embedMethod = coordType.GetMethod("EmbedIntoSaveFile", All, null, Type.EmptyTypes, null);
                _prepareRestoreMethod = coordType.GetMethod("PrepareRestoreFromSaveFile", All, null, Type.EmptyTypes, null);

                var bridgeType = cclAsm.GetType("CUCoreLib.Networking.MultiplayerBridge", false);
                _getScopeMethod = bridgeType?.GetMethod("GetKrokMpSaveScope", All, null,
                    new[] { typeof(string).MakeByRefType() }, null);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsEnabledByPolicy()
        {
            var reg = TogetherCompat.GetSharedRegistry();
            if (reg.TryGetValue(KeyOverride, out var overrideObj) && overrideObj is Func<bool> policy)
            {
                try { return policy(); }
                catch { return true; }
            }
            // Standalone CUCharacterLib defaults to enabled.
            return true;
        }

        private static bool CheckExternalConflict(bool force, out string owners)
        {
            int now = Environment.TickCount;
            if (!force && unchecked(now - _nextExternalCheckTick) < 0)
            {
                owners = _externalConflictOwners;
                return _externalConflictCached;
            }
            _nextExternalCheckTick = unchecked(now + 2000);

            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectExternalOwners(_tryGetSavePathMethod, found);
            CollectExternalOwners(_embedMethod, found);
            CollectExternalOwners(_prepareRestoreMethod, found);
            CollectExternalOwners(_getScopeMethod, found);

            _externalConflictCached = found.Count > 0;
            _externalConflictOwners = _externalConflictCached ? string.Join(", ", found) : string.Empty;
            owners = _externalConflictOwners;
            return _externalConflictCached;
        }

        private static void CollectExternalOwners(MethodBase method, HashSet<string> destination)
        {
            if (method == null) return;
            try
            {
                var info = Harmony.GetPatchInfo(method);
                if (info == null) return;
                AddOwners(info.Prefixes, destination);
                AddOwners(info.Postfixes, destination);
                AddOwners(info.Transpilers, destination);
                AddOwners(info.Finalizers, destination);
            }
            catch
            {
                // ignore inspection errors
            }
        }

        private static void AddOwners(IEnumerable<Patch> patches, HashSet<string> destination)
        {
            if (patches == null) return;
            foreach (var patch in patches)
            {
                var owner = patch?.owner;
                if (string.IsNullOrEmpty(owner) || KnownOwners.Contains(owner)) continue;
                destination.Add(owner);
            }
        }

        private static void AfterTryGetSavePath(bool __0, ref object __1, ref string __2, ref bool __result)
        {
            try
            {
                if (!IsEnabledByPolicy())
                {
                    SetStatus("disabled", "已由配置关闭", publish: true);
                    return;
                }

                if (CheckExternalConflict(force: false, out var conflictOwners))
                {
                    SetStatus("yielded_external", "外部补丁接管：" + conflictOwners, publish: true);
                    return;
                }

                if (!TogetherCompat.IsRunning || !TogetherCompat.IsServer) return;

                string actualPath = __0 ? TogetherCompat.CurrentWritingFile : TogetherCompat.CurrentLoadingFile;
                if (string.IsNullOrEmpty(actualPath) || !File.Exists(actualPath)) return;

                if (__result && !string.IsNullOrEmpty(__2) && PathsEqual(__2, actualPath) && !Equals(__1, _sharedScopeValue))
                {
                    SetStatus("yielded_native", "CCL 原生已支持当前路径", publish: true);
                    return;
                }

                __1 = _playerScopeValue;
                __2 = actualPath;
                __result = true;
                SetStatus("active", "已接管 Together 玩家存档路径（" + OwnerName + "）", publish: true);
            }
            catch (Exception ex)
            {
                SetStatus("failed", ex.GetBaseException().Message, publish: true);
            }
        }

        private static bool PathsEqual(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a),
                    Path.GetFullPath(b),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void SetStatus(string state, string note, bool publish)
        {
            State = state ?? "unavailable";
            Note = note ?? string.Empty;
            if (!publish) return;
            try
            {
                var reg = TogetherCompat.GetSharedRegistry();
                reg[KeyState] = State;
                reg[KeyNote] = Note;
            }
            catch
            {
                // ignore
            }
        }

        private static void Log(string message)
        {
            CharacterLibPlugin.Log?.LogInfo("[CUCharacterLib][CclMpSaveFix] " + message);
        }

        private static void Warn(string message)
        {
            CharacterLibPlugin.Log?.LogWarning("[CUCharacterLib][CclMpSaveFix] " + message);
        }
    }
}
