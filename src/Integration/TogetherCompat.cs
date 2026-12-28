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
    /// Stable compatibility facade over CasualtiesMP (Together 5.5.x).
    /// Resolves Together members lazily by signature so CUCharacterLib does not
    /// break on parameter/member renames across 5.5.8 / 5.5.9 / 5.5.11+.
    /// Never locks out permanently when CasualtiesMP loads later.
    /// </summary>
    internal static class TogetherCompat
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        internal const string SharedRegistryKey = "CUMod.TogetherCompat.Registry.v1";

        private static readonly object InitLock = new object();
        private static Assembly _mpAssembly;
        private static bool _loadHookInstalled;

        private static Type _netType;
        private static PropertyInfo _netIsRunning;
        private static PropertyInfo _netIsServer;
        private static PropertyInfo _netIsHost;
        private static PropertyInfo _netIsClient;
        private static PropertyInfo _netIsDedicatedServer;

        private static Type _pluginType;
        private static PropertyInfo _pluginInitialized;
        private static FieldInfo _pluginInitializedField;
        private static PropertyInfo _pluginForceDisabled;
        private static FieldInfo _pluginForceDisabledField;

        private static Type _savesystemPatchType;
        private static MethodInfo _writeBodyMethod;
        private static FieldInfo _loadContextField;
        private static FieldInfo _writeContextField;
        private static FieldInfo _writeContextFallback1;
        private static FieldInfo _writeContextFallback2;
        private static bool _writeContextIsScoped;
        private static PropertyInfo _usesSlotLayout;
        private static PropertyInfo _slotArmed;
        private static MethodInfo _resolvePlayerFile;
        private static MethodInfo _playerSavePath;

        private static Type _scavPlayerType;
        private static FieldInfo _localPlayerField;
        private static PropertyInfo _localPlayerProp;
        private static MethodInfo _playerForBody;
        private static MethodInfo _playerGetPersistentId;
        private static FieldInfo _playerBodyField;
        private static PropertyInfo _playerBodyProp;
        private static MethodInfo _playerOnDestroyMethod;
        private static FieldInfo _playerSelectedCharField;
        private static PropertyInfo _playerIdProp;
        private static PropertyInfo _allPlayersProp;
        private static FieldInfo _playersByIdField;
        private static FieldInfo _knetidIdField;

        private static Type _charSelectWaitType;
        private static PropertyInfo _cswWaitingProp;
        private static PropertyInfo _cswSpeciesLockedProp;
        private static MethodInfo _cswOnLocalBrowsed;
        private static MethodInfo _cswClientEnterWait;
        private static MethodInfo _cswClientEnterLateJoinPick;
        private static FieldInfo _cswSelectionsField;

        private static Type _charSpawnType;
        private static MethodInfo _spawnApplySelectedToSyncBody;
        private static MethodInfo _spawnServerRebuildIfMismatch;
        private static MethodInfo _spawnClientRebuildLocalIfNeeded;

        private static Type _netBodyType;
        private static PropertyInfo _syncBodyProp;
        private static Type _syncBodyType;
        private static MethodInfo _syncBodyOnCharChanged;

        private static Type _mpBodyType;
        private static MethodInfo _mpBodyResetToStock;
        private static MethodInfo _mpBodyApplyLocalSkin;
        private static MethodInfo _mpBodyApplyRemoteSkin;
        private static Type _mpSkinSyncType;
        private static MethodInfo _mpSkinOnBodyPartReady;
        private static Type _skinSpriteReplacerType;
        private static FieldInfo _ssrActiveField;
        private static FieldInfo _ssrSpritesField;

        private static Type _playerSavedStateType;
        private static ConstructorInfo _stateCaptureCtor;
        private static MethodInfo _stateApplyMethod;
        private static FieldInfo _stateMindMemoryField;

        private static ISet<string> _localOnlyCommands;

        private static readonly HashSet<int> PatchedWriteHooks = new HashSet<int>();
        private static readonly HashSet<int> PatchedDisconnectHooks = new HashSet<int>();
        private static readonly HashSet<int> PatchedPlayerDisconnectHooks = new HashSet<int>();
        private static readonly HashSet<int> PatchedCharSelectHooks = new HashSet<int>();
        private static readonly HashSet<int> PatchedSpeciesRebuildHooks = new HashSet<int>();
        private static readonly HashSet<int> PatchedSkinHooks = new HashSet<int>();

        [ThreadStatic]
        private static Stack<string> _loadRunStack;

        [ThreadStatic]
        private static bool _rebuildingSpecies;

        internal static bool IsLoaded => EnsureAssemblyResolved() != null;
        internal static string TogetherVersion { get; private set; } = string.Empty;
        internal static string WriteMethodName => _writeBodyMethod?.Name ?? string.Empty;
        internal static string LoadFieldName => _loadContextField?.Name ?? string.Empty;
        internal static string WriteFieldName => _writeContextField?.Name ?? string.Empty;
        internal static string PlayerFileMethodName => (_resolvePlayerFile ?? _playerSavePath)?.Name ?? string.Empty;
        internal static bool HasBodyWriteMethod => _writeBodyMethod != null;
        internal static bool HasSyncBodyMember => _syncBodyProp != null;

        internal static bool IsRunning => ReadBool(_netIsRunning);
        internal static bool IsServer => ReadBool(_netIsServer);
        internal static bool IsHost => ReadBool(_netIsHost);
        internal static bool IsClient => ReadBool(_netIsClient);
        internal static bool IsDedicatedServer => ReadBool(_netIsDedicatedServer);

        internal static bool IsReady
        {
            get
            {
                if (!IsLoaded) return false;
                bool? init = ReadBoolMember(_pluginInitialized, _pluginInitializedField);
                bool? disabled = ReadBoolMember(_pluginForceDisabled, _pluginForceDisabledField);
                if (init.HasValue && !init.Value) return false;
                if (disabled.HasValue && disabled.Value) return false;
                return true;
            }
        }

        internal static bool UsesSlotLayout => ReadBool(_usesSlotLayout);
        internal static bool SlotArmed => ReadBool(_slotArmed);
        internal static bool IsFlatSlotActive => IsRunning && UsesSlotLayout;

        internal static string CurrentLoadingFile
        {
            get
            {
                EnsureAssemblyResolved();
                string fromField = ReadString(_loadContextField);
                if (!string.IsNullOrEmpty(fromField)) return fromField;
                if (_loadRunStack != null && _loadRunStack.Count > 0)
                {
                    string captured = _loadRunStack.Peek();
                    if (!string.IsNullOrEmpty(captured)) return captured;
                }
                return null;
            }
        }

        internal static string CurrentWritingFile
        {
            get
            {
                EnsureAssemblyResolved();
                string primary = ReadString(_writeContextField);
                if (!string.IsNullOrEmpty(primary)) return primary;
                if (_writeContextIsScoped) return null;
                string fb1 = ReadString(_writeContextFallback1);
                if (!string.IsNullOrEmpty(fb1)) return fb1;
                string fb2 = ReadString(_writeContextFallback2);
                if (!string.IsNullOrEmpty(fb2)) return fb2;
                return null;
            }
        }

        internal static bool IsLoadingPlayer => !string.IsNullOrEmpty(CurrentLoadingFile);

        internal static ConcurrentDictionary<string, object> GetSharedRegistry()
        {
            lock (typeof(AppDomain))
            {
                if (AppDomain.CurrentDomain.GetData(SharedRegistryKey) is ConcurrentDictionary<string, object> existing)
                    return existing;
                var created = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
                AppDomain.CurrentDomain.SetData(SharedRegistryKey, created);
                return created;
            }
        }

        internal static void Install(Harmony harmony)
        {
            if (harmony == null) return;
            lock (InitLock)
            {
                EnsureLoadScopeHook(harmony);
                var mp = EnsureAssemblyResolved();
                if (mp != null) PublishDiagnostics();
            }
        }

        private static void EnsureLoadScopeHook(Harmony harmony)
        {
            if (_loadHookInstalled || harmony == null) return;
            try
            {
                var tryLoadGame = typeof(SaveSystem).GetMethod("TryLoadGame", All, null, Type.EmptyTypes, null);
                if (tryLoadGame == null) return;
                harmony.Patch(
                    tryLoadGame,
                    prefix: new HarmonyMethod(typeof(TogetherCompat), nameof(OnTryLoadGamePrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(TogetherCompat), nameof(OnTryLoadGameFinalizer)) { priority = Priority.Last });
                _loadHookInstalled = true;
            }
            catch (Exception ex)
            {
                Warn("failed to install SaveSystem.TryLoadGame load-scope tracker: " + ex.GetBaseException().Message);
            }
        }

        private static void OnTryLoadGamePrefix()
        {
            var stack = _loadRunStack ?? (_loadRunStack = new Stack<string>(2));
            stack.Push(SaveSystem.runToLoad ?? string.Empty);
        }

        private static Exception OnTryLoadGameFinalizer(Exception __exception)
        {
            if (_loadRunStack != null && _loadRunStack.Count > 0)
                _loadRunStack.Pop();
            return __exception;
        }

        private static Assembly EnsureAssemblyResolved()
        {
            if (_mpAssembly != null) return _mpAssembly;
            lock (InitLock)
            {
                if (_mpAssembly != null) return _mpAssembly;
                var mp = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "CasualtiesMP", StringComparison.OrdinalIgnoreCase));
                if (mp == null) return null;
                BindMembers(mp);
                _mpAssembly = mp;
                return _mpAssembly;
            }
        }

        private static void BindMembers(Assembly mp)
        {
            try { TogetherVersion = mp.GetName().Version?.ToString() ?? string.Empty; }
            catch { TogetherVersion = string.Empty; }

            _netType = mp.GetType("Together.Net", false);
            _netIsRunning = _netType?.GetProperty("IsRunning", All);
            _netIsServer = _netType?.GetProperty("IsServer", All);
            _netIsHost = _netType?.GetProperty("IsHost", All);
            _netIsClient = _netType?.GetProperty("IsClient", All);
            _netIsDedicatedServer = _netType?.GetProperty("IsDedicatedServer", All);

            _pluginType = mp.GetType("Together.Plugin", false);
            _pluginInitialized = _pluginType?.GetProperty("SUCCESFULLY_INITIALIZED", All);
            _pluginInitializedField = _pluginType?.GetField("SUCCESFULLY_INITIALIZED", All);
            _pluginForceDisabled = _pluginType?.GetProperty("FORCE_DISABLE_MP_MOD", All);
            _pluginForceDisabledField = _pluginType?.GetField("FORCE_DISABLE_MP_MOD", All);

            _savesystemPatchType = mp.GetType("Together.SavesystemPatch", false);
            if (_savesystemPatchType != null)
            {
                // Together 5.5.11+ renamed WriteBodyFile -> WriteSaveForBody.
                _writeBodyMethod =
                    FindMethod(_savesystemPatchType, "WriteSaveForBody", typeof(string), typeof(Body)) ??
                    FindMethod(_savesystemPatchType, "WriteBodyFile", typeof(string), typeof(Body));

                // Together 5.5.11+ renamed LastLoadedFile -> ContextLoadingFile.
                _loadContextField =
                    FindStringField(_savesystemPatchType, "ContextLoadingFile") ??
                    FindStringField(_savesystemPatchType, "LastLoadedFile");

                // Write context file: 5.5.11+ uses ContextWritingFile; 5.5.8/5.5.9 use ForcedSaveFile / LastWrittenFile.
                _writeContextField = FindStringField(_savesystemPatchType, "ContextWritingFile");
                _writeContextFallback1 = FindStringField(_savesystemPatchType, "ForcedSaveFile");
                _writeContextFallback2 = FindStringField(_savesystemPatchType, "LastWrittenFile");
                if (_writeContextField == null)
                {
                    _writeContextField = _writeContextFallback1 ?? _writeContextFallback2;
                    if (_writeContextField == _writeContextFallback1) _writeContextFallback1 = null;
                    else if (_writeContextField == _writeContextFallback2) _writeContextFallback2 = null;
                }
                _writeContextIsScoped = _writeContextField != null &&
                    string.Equals(_writeContextField.Name, "ContextWritingFile", StringComparison.Ordinal);

                _usesSlotLayout = _savesystemPatchType.GetProperty("UsesSlotLayout", All);
                _slotArmed = _savesystemPatchType.GetProperty("SlotArmed", All);
            }

            _scavPlayerType = mp.GetType("Together.ScavPlayer", false);
            if (_scavPlayerType != null)
            {
                _localPlayerField = _scavPlayerType.GetField("LocalPlayer", All);
                _localPlayerProp = _scavPlayerType.GetProperty("LocalPlayer", All);
                _playerForBody = FindMethod(_scavPlayerType, "GetPlayerFromBody", typeof(Body));
                _playerGetPersistentId = FindMethod(_scavPlayerType, "GetPersistentId");
                var bodyField = _scavPlayerType.GetField("body", All);
                if (bodyField != null && bodyField.FieldType == typeof(Body)) _playerBodyField = bodyField;
                var bodyProp = _scavPlayerType.GetProperty("body", All);
                if (bodyProp != null && bodyProp.PropertyType == typeof(Body)) _playerBodyProp = bodyProp;
                _playerOnDestroyMethod = FindMethod(_scavPlayerType, "OnDestroy");
                var selectedField = _scavPlayerType.GetField("selectedCharacter", All);
                if (selectedField != null && selectedField.FieldType == typeof(byte)) _playerSelectedCharField = selectedField;
                _playerIdProp = _scavPlayerType.GetProperty("playerId", All);
                if (_playerIdProp != null && _playerIdProp.PropertyType.IsValueType)
                    _knetidIdField = _playerIdProp.PropertyType.GetField("id", All);
                _allPlayersProp = _scavPlayerType.GetProperty("AllPlayers", All);
                _playersByIdField = _scavPlayerType.GetField("ClientIdToPlayerDict", All);
                if (_savesystemPatchType != null)
                {
                    _resolvePlayerFile = FindMethod(_savesystemPatchType, "ResolvePlayerFile", _scavPlayerType);
                    _playerSavePath = FindMethod(_savesystemPatchType, "PlayerSavePath", _scavPlayerType);
                }
            }

            _netBodyType = mp.GetType("Together.NetBody", false);
            _syncBodyProp = _netBodyType?.GetProperty("syncBody", All);
            _syncBodyType = _syncBodyProp?.PropertyType;
            if (_syncBodyType != null)
                _syncBodyOnCharChanged = FindMethod(_syncBodyType, "OnCharacterSelectedChanged");
            if (_syncBodyProp == null)
                Warn("Together.NetBody.syncBody unavailable; network item grants suspended.");

            _mpBodyType = mp.GetType("MpBody", false);
            if (_mpBodyType != null)
            {
                _mpBodyResetToStock = FindMethod(_mpBodyType, "ResetBodyToStock", typeof(Body));
                _mpBodyApplyLocalSkin = _mpBodyType.GetMethods(All)
                    .FirstOrDefault(m => string.Equals(m.Name, "ApplyLocalSkin", StringComparison.Ordinal));
                _mpBodyApplyRemoteSkin = _mpBodyType.GetMethods(All)
                    .FirstOrDefault(m => string.Equals(m.Name, "ApplyRemoteSkin", StringComparison.Ordinal));
            }
            _mpSkinSyncType = mp.GetType("MpSkinSync", false);
            if (_mpSkinSyncType != null)
                _mpSkinOnBodyPartReady = FindMethod(_mpSkinSyncType, "OnBodyPartReady", typeof(Body));
            _skinSpriteReplacerType = mp.GetType("SkinSpriteReplacer", false);
            if (_skinSpriteReplacerType != null)
            {
                _ssrActiveField = _skinSpriteReplacerType.GetField("<Active>k__BackingField", All);
                _ssrSpritesField = _skinSpriteReplacerType.GetField("<Sprites>k__BackingField", All);
            }

            _charSelectWaitType = mp.GetType("Together.CharacterSelectWait", false);
            if (_charSelectWaitType != null)
            {
                _cswWaitingProp = _charSelectWaitType.GetProperty("Waiting", All);
                _cswSpeciesLockedProp = _charSelectWaitType.GetProperty("SpeciesLocked", All);
                _cswOnLocalBrowsed = FindMethod(_charSelectWaitType, "OnLocalCharacterBrowsed", typeof(int));
                _cswClientEnterWait = _charSelectWaitType.GetMethods(All)
                    .FirstOrDefault(m => string.Equals(m.Name, "Client_EnterWait", StringComparison.Ordinal));
                _cswClientEnterLateJoinPick = FindMethod(_charSelectWaitType, "Client_EnterLateJoinPick");
                _cswSelectionsField = _charSelectWaitType.GetField("_selections", All);
            }

            _charSpawnType = mp.GetType("Together.CharacterSpawn", false);
            if (_charSpawnType != null)
            {
                if (_syncBodyType != null && _scavPlayerType != null)
                    _spawnApplySelectedToSyncBody = FindMethod(_charSpawnType, "ApplySelectedToSyncBody", _syncBodyType, _scavPlayerType);
                if (_scavPlayerType != null)
                    _spawnServerRebuildIfMismatch = FindMethod(_charSpawnType, "ServerRebuildBodyIfSpeciesMismatch", _scavPlayerType);
                if (_scavPlayerType != null && _syncBodyType != null)
                    _spawnClientRebuildLocalIfNeeded = FindMethod(_charSpawnType, "ClientRebuildLocalBodyIfNeeded", _scavPlayerType, _syncBodyType, typeof(int));
            }

            _playerSavedStateType = mp.GetType("Together.PlayerSavedState", false);
            if (_playerSavedStateType != null)
            {
                var sig = new[] { typeof(Body) };
                _stateCaptureCtor = _playerSavedStateType.GetConstructor(All, null, sig, null);
                _stateApplyMethod = _playerSavedStateType.GetMethod("Apply", All, null, sig, null);
                var mindField = _playerSavedStateType.GetField("MindMemory", All);
                if (mindField != null && mindField.FieldType == typeof(Dictionary<string, string>))
                    _stateMindMemoryField = mindField;
            }

            _localOnlyCommands = mp.GetType("Together.Con", false)?
                .GetField("localonly_commands", All)?
                .GetValue(null) as ISet<string>;
        }

        private static void PublishDiagnostics()
        {
            try
            {
                var reg = GetSharedRegistry();
                reg["together.version"] = TogetherVersion;
                reg["together.writeMethod"] = WriteMethodName;
                reg["together.loadField"] = LoadFieldName;
                reg["together.writeField"] = WriteFieldName;
                reg["together.provider"] = "CUCharacterLib";
            }
            catch
            {
                // diagnostics are best-effort
            }
        }

        internal static bool TryInstallBodyWriteHook(Harmony harmony, MethodInfo postfix)
        {
            if (harmony == null || postfix == null || EnsureAssemblyResolved() == null || _writeBodyMethod == null)
                return false;
            lock (InitLock)
            {
                int key = postfix.MetadataToken ^ (harmony.Id?.GetHashCode() ?? 0);
                if (PatchedWriteHooks.Contains(key)) return true;
                harmony.Patch(_writeBodyMethod, postfix: new HarmonyMethod(postfix));
                PatchedWriteHooks.Add(key);
                return true;
            }
        }

        internal static bool TryInstallDisconnectHooks(Harmony harmony, MethodInfo parkPostfix, MethodInfo resumePrefix)
        {
            if (harmony == null || EnsureAssemblyResolved() == null) return false;
            if (_stateCaptureCtor == null || _stateApplyMethod == null || _stateMindMemoryField == null)
                return false;
            lock (InitLock)
            {
                int key = ((parkPostfix?.MetadataToken ?? 0) * 397) ^ (resumePrefix?.MetadataToken ?? 0);
                if (PatchedDisconnectHooks.Contains(key)) return true;
                if (parkPostfix != null)
                    harmony.Patch(_stateCaptureCtor, postfix: new HarmonyMethod(parkPostfix));
                if (resumePrefix != null)
                    harmony.Patch(_stateApplyMethod, prefix: new HarmonyMethod(resumePrefix));
                PatchedDisconnectHooks.Add(key);
                return true;
            }
        }

        internal static bool TryInstallPlayerDisconnectHook(Harmony harmony, MethodInfo onDestroyPrefix)
        {
            if (harmony == null || onDestroyPrefix == null || EnsureAssemblyResolved() == null || _playerOnDestroyMethod == null)
                return false;
            lock (InitLock)
            {
                int key = onDestroyPrefix.MetadataToken ^ (harmony.Id?.GetHashCode() ?? 0);
                if (PatchedPlayerDisconnectHooks.Contains(key)) return true;
                harmony.Patch(_playerOnDestroyMethod, prefix: new HarmonyMethod(onDestroyPrefix) { priority = Priority.First });
                PatchedPlayerDisconnectHooks.Add(key);
                return true;
            }
        }

        internal static bool TryGetPersistentId(Body body, out string persistentId)
        {
            persistentId = null;
            if (body == null || EnsureAssemblyResolved() == null || _playerForBody == null || _playerGetPersistentId == null)
                return false;
            try
            {
                var playerObject = _playerForBody.Invoke(null, new object[] { body });
                return TryGetPersistentIdFromPlayer(playerObject, out persistentId);
            }
            catch
            {
                persistentId = null;
                return false;
            }
        }

        internal static bool TryGetPersistentIdFromPlayer(object scavPlayer, out string persistentId)
        {
            persistentId = null;
            if (scavPlayer == null || EnsureAssemblyResolved() == null || _playerGetPersistentId == null)
                return false;
            try
            {
                persistentId = _playerGetPersistentId.Invoke(scavPlayer, null) as string;
                return !string.IsNullOrEmpty(persistentId);
            }
            catch
            {
                persistentId = null;
                return false;
            }
        }

        internal static bool TryGetPlayerBody(object scavPlayer, out Body body)
        {
            body = null;
            if (scavPlayer == null || EnsureAssemblyResolved() == null)
                return false;
            try
            {
                if (_playerBodyField != null)
                    body = _playerBodyField.GetValue(scavPlayer) as Body;
                else if (_playerBodyProp != null && _playerBodyProp.CanRead)
                    body = _playerBodyProp.GetValue(scavPlayer, null) as Body;
                return body != null;
            }
            catch
            {
                body = null;
                return false;
            }
        }

        internal static bool CanResolvePlayerSavePath =>
            EnsureAssemblyResolved() != null && _playerForBody != null && (_resolvePlayerFile != null || _playerSavePath != null);

        internal static bool CanCheckHostPlayer =>
            EnsureAssemblyResolved() != null && _playerForBody != null && (_localPlayerField != null || _localPlayerProp != null);

        internal static bool TryGetPlayerSavePath(Body body, out string path)
        {
            path = null;
            if (body == null || !CanResolvePlayerSavePath) return false;
            try
            {
                var playerObject = _playerForBody.Invoke(null, new object[] { body });
                if (playerObject == null) return false;
                if (_resolvePlayerFile != null)
                {
                    path = _resolvePlayerFile.Invoke(null, new[] { playerObject }) as string;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)) return true;
                }
                if (_playerSavePath != null)
                {
                    path = _playerSavePath.Invoke(null, new[] { playerObject }) as string;
                    return !string.IsNullOrEmpty(path);
                }
                return !string.IsNullOrEmpty(path);
            }
            catch
            {
                path = null;
                return false;
            }
        }

        internal static bool IsHostPlayer(Body body)
        {
            if (body == null || !CanCheckHostPlayer) return false;
            try
            {
                var local = _localPlayerField != null ? _localPlayerField.GetValue(null) : _localPlayerProp?.GetValue(null, null);
                return local != null && ReferenceEquals(local, _playerForBody.Invoke(null, new object[] { body }));
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasSyncBody(Body body)
        {
            if (body == null || EnsureAssemblyResolved() == null || _syncBodyProp == null || _netBodyType == null)
                return false;
            try
            {
                // NetBody.netId throws while the owner is joining. Read the backing sync reference only.
                var netBody = body.GetComponent(_netBodyType);
                return netBody != null && _syncBodyProp.GetValue(netBody, null) != null;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsCharSelectWaiting => ReadBool(_cswWaitingProp);
        internal static bool IsSpeciesLocked => ReadBool(_cswSpeciesLockedProp);

        internal static void NotifyLocalTemplateSelected(int template)
        {
            if (EnsureAssemblyResolved() == null || !IsRunning || IsSpeciesLocked) return;
            if (template < 0) template = 0;
            if (template > 2) template = 2;
            try
            {
                PreRunScript.characterSelected = template;
                var local = _localPlayerField != null ? _localPlayerField.GetValue(null) : _localPlayerProp?.GetValue(null, null);
                if (local != null && _playerSelectedCharField != null)
                    _playerSelectedCharField.SetValue(local, (byte)template);
                if (IsCharSelectWaiting && _cswOnLocalBrowsed != null)
                    _cswOnLocalBrowsed.Invoke(null, new object[] { template });
            }
            catch (Exception ex)
            {
                Warn("NotifyLocalTemplateSelected failed: " + ex.GetBaseException().Message);
            }
        }

        internal static bool TryInstallCharSelectHooks(Harmony harmony, MethodInfo afterEnterWait)
        {
            if (harmony == null || afterEnterWait == null || EnsureAssemblyResolved() == null) return false;
            lock (InitLock)
            {
                int key = afterEnterWait.MetadataToken ^ (harmony.Id?.GetHashCode() ?? 0);
                if (PatchedCharSelectHooks.Contains(key)) return true;
                bool any = false;
                if (_cswClientEnterWait != null)
                {
                    harmony.Patch(_cswClientEnterWait, postfix: new HarmonyMethod(afterEnterWait));
                    any = true;
                }
                if (_cswClientEnterLateJoinPick != null)
                {
                    harmony.Patch(_cswClientEnterLateJoinPick, postfix: new HarmonyMethod(afterEnterWait));
                    any = true;
                }
                if (any) PatchedCharSelectHooks.Add(key);
                return any;
            }
        }

        internal static bool TryInstallSpeciesRebuildHooks(Harmony harmony, MethodInfo afterClientLocalRebuild, MethodInfo afterSyncSpeciesChanged)
        {
            if (harmony == null || EnsureAssemblyResolved() == null) return false;
            lock (InitLock)
            {
                int key = ((afterClientLocalRebuild?.MetadataToken ?? 0) * 397) ^ (afterSyncSpeciesChanged?.MetadataToken ?? 0);
                if (PatchedSpeciesRebuildHooks.Contains(key)) return true;
                bool any = false;
                if (_spawnClientRebuildLocalIfNeeded != null && afterClientLocalRebuild != null)
                {
                    harmony.Patch(_spawnClientRebuildLocalIfNeeded, postfix: new HarmonyMethod(afterClientLocalRebuild));
                    any = true;
                }
                if (_syncBodyOnCharChanged != null && afterSyncSpeciesChanged != null)
                {
                    harmony.Patch(_syncBodyOnCharChanged, postfix: new HarmonyMethod(afterSyncSpeciesChanged));
                    any = true;
                }
                if (any) PatchedSpeciesRebuildHooks.Add(key);
                return any;
            }
        }

        private static bool CanReadServerPlayers() =>
            EnsureAssemblyResolved() != null && IsRunning && IsServer &&
            _playerIdProp != null && _knetidIdField?.FieldType == typeof(ushort);

        private static bool TryReadPlayerId(object player, out uint clientId, out object key)
        {
            clientId = 0;
            key = null;
            if (player == null || (player is UnityEngine.Object unityPlayer && unityPlayer == null)) return false;
            key = _playerIdProp.GetValue(player, null);
            if (key == null || !(_knetidIdField.GetValue(key) is ushort id)) return false;
            clientId = id;
            return true;
        }

        // The roster includes players still choosing a species or waiting for a new Body.
        // A partial snapshot must never be used to infer that a player disconnected.
        internal static bool TrySnapshotServerPlayers(Dictionary<uint, object> players)
        {
            if (players == null) return false;
            players.Clear();
            bool complete = false;
            try
            {
                if (!CanReadServerPlayers()) return false;
                var byId = _playersByIdField?.GetValue(null) as System.Collections.IDictionary;
                var all = byId?.Values ?? (_allPlayersProp?.GetValue(null, null) as System.Collections.IEnumerable);
                if (all == null) return false;
                foreach (var player in all)
                {
                    if (!TryReadPlayerId(player, out uint id, out var key) || players.ContainsKey(id)) return false;
                    if (byId != null && !ReferenceEquals(byId[key], player)) return false;
                    players.Add(id, player);
                }
                complete = byId == null || byId.Count == players.Count;
                return complete;
            }
            catch (Exception) { return false; }
            finally
            {
                if (!complete) players.Clear();
            }
        }

        internal static bool TryGetServerPlayer(uint clientId, out object player)
        {
            player = null;
            if (clientId > ushort.MaxValue) return false;
            try
            {
                if (!CanReadServerPlayers()) return false;
                if (_playersByIdField?.GetValue(null) is System.Collections.IDictionary byId)
                {
                    var key = Activator.CreateInstance(_playerIdProp.PropertyType);
                    _knetidIdField.SetValue(key, (ushort)clientId);
                    var candidate = byId[key];
                    if (!TryReadPlayerId(candidate, out uint id, out _) || id != clientId) return false;
                    player = candidate;
                    return true;
                }
                if (!(_allPlayersProp?.GetValue(null, null) is System.Collections.IEnumerable all)) return false;
                foreach (var candidate in all)
                {
                    if (!TryReadPlayerId(candidate, out uint id, out _) || id != clientId) continue;
                    player = candidate;
                    return true;
                }
            }
            catch (Exception) { return false; }
            return false;
        }

        internal static bool TrySetServerLobbySpecies(uint clientId, int template)
        {
            if (!TryGetServerPlayer(clientId, out var plr) || _playerSelectedCharField == null)
                return false;
            if (template < 0) template = 0;
            if (template > 2) template = 2;
            try
            {
                var idObj = _playerIdProp.GetValue(plr, null);
                _playerSelectedCharField.SetValue(plr, (byte)template);
                if (_cswSelectionsField?.GetValue(null) is System.Collections.IDictionary dict && dict.Contains(idObj))
                    dict[idObj] = (byte)template;
                return true;
            }
            catch (Exception ex)
            {
                Warn("TrySetServerLobbySpecies failed: " + ex.GetBaseException().Message);
            }
            return false;
        }

        internal static void DisableTogetherSkinReplacers(Body body)
        {
            if (body == null || EnsureAssemblyResolved() == null || _skinSpriteReplacerType == null ||
                _ssrActiveField == null || _ssrSpritesField == null)
                return;
            try
            {
                var replacers = body.GetComponentsInChildren(_skinSpriteReplacerType, true);
                if (replacers == null) return;
                for (int i = 0; i < replacers.Length; i++)
                {
                    var replacer = replacers[i];
                    if (replacer == null) continue;
                    // Never Destroy(): SkinSpriteReplacer.OnDestroy() calls Restore() at end of frame.
                    _ssrActiveField.SetValue(replacer, false);
                    _ssrSpritesField.SetValue(replacer, null);
                }
            }
            catch (Exception ex)
            {
                Warn("DisableTogetherSkinReplacers failed: " + ex.GetBaseException().Message);
            }
        }

        internal static bool TryInstallSkinGuardHooks(Harmony harmony, MethodInfo afterBodySkinReset, MethodInfo afterAnySkinApplied)
        {
            if (harmony == null || EnsureAssemblyResolved() == null) return false;
            lock (InitLock)
            {
                int key = ((afterBodySkinReset?.MetadataToken ?? 0) * 397) ^ (afterAnySkinApplied?.MetadataToken ?? 0);
                if (PatchedSkinHooks.Contains(key)) return true;
                bool any = false;
                if (afterBodySkinReset != null)
                {
                    var hm = new HarmonyMethod(afterBodySkinReset);
                    if (_mpBodyResetToStock != null)
                    {
                        harmony.Patch(_mpBodyResetToStock, postfix: hm);
                        any = true;
                    }
                    if (_mpSkinOnBodyPartReady != null)
                    {
                        harmony.Patch(_mpSkinOnBodyPartReady, postfix: hm);
                        any = true;
                    }
                }
                if (afterAnySkinApplied != null)
                {
                    var hm = new HarmonyMethod(afterAnySkinApplied);
                    if (_mpBodyApplyLocalSkin != null)
                    {
                        harmony.Patch(_mpBodyApplyLocalSkin, postfix: hm);
                        any = true;
                    }
                    if (_mpBodyApplyRemoteSkin != null)
                    {
                        harmony.Patch(_mpBodyApplyRemoteSkin, postfix: hm);
                        any = true;
                    }
                }
                if (any) PatchedSkinHooks.Add(key);
                return any;
            }
        }

        internal static bool TryEnsureServerPlayerTemplate(Body body, int template, out Body activeBody)
        {
            activeBody = body;
            if (body == null || EnsureAssemblyResolved() == null || !IsRunning || !IsServer || _rebuildingSpecies)
                return false;
            if (template < 0) template = 0;
            if (template > 2) template = 2;
            try
            {
                var plr = _playerForBody?.Invoke(null, new object[] { body });
                if (plr == null) return false;
                bool needRebuild = body.charType != template;
                if (_playerSelectedCharField != null)
                {
                    object currentSel = _playerSelectedCharField.GetValue(plr);
                    if (!(currentSel is byte b && b == (byte)template))
                        _playerSelectedCharField.SetValue(plr, (byte)template);
                }
                if (needRebuild && _spawnServerRebuildIfMismatch != null)
                {
                    _rebuildingSpecies = true;
                    try
                    {
                        _spawnServerRebuildIfMismatch.Invoke(null, new[] { plr });
                    }
                    finally
                    {
                        _rebuildingSpecies = false;
                    }
                    if (TryGetPlayerBody(plr, out var rebuilt) && rebuilt != null)
                        activeBody = rebuilt;
                    return true;
                }
                if (_netBodyType != null && _syncBodyProp != null && _spawnApplySelectedToSyncBody != null)
                {
                    var netBody = body.GetComponent(_netBodyType);
                    var sb = netBody != null ? _syncBodyProp.GetValue(netBody, null) : null;
                    if (sb != null) _spawnApplySelectedToSyncBody.Invoke(null, new[] { sb, plr });
                }
                return false;
            }
            catch (Exception ex)
            {
                Warn("TryEnsureServerPlayerTemplate failed: " + ex.GetBaseException().Message);
                return false;
            }
        }

        internal static bool TryRegisterLocalOnlyCommand(string command)
        {
            if (string.IsNullOrEmpty(command) || EnsureAssemblyResolved() == null) return false;
            if (_localOnlyCommands == null)
            {
                _localOnlyCommands = _mpAssembly?.GetType("Together.Con", false)?
                    .GetField("localonly_commands", All)?
                    .GetValue(null) as ISet<string>;
            }
            if (_localOnlyCommands == null) return false;
            _localOnlyCommands.Add(command);
            return true;
        }

        internal static string GetDiagnosticsSummary()
        {
            if (!IsLoaded) return "Together=not-loaded";
            return "Together=" + TogetherVersion +
                ", writeMethod=" + (string.IsNullOrEmpty(WriteMethodName) ? "missing" : WriteMethodName) +
                ", loadField=" + (string.IsNullOrEmpty(LoadFieldName) ? "missing" : LoadFieldName) +
                ", writeField=" + (string.IsNullOrEmpty(WriteFieldName) ? "missing" : WriteFieldName) +
                ", playerFile=" + (string.IsNullOrEmpty(PlayerFileMethodName) ? "missing" : PlayerFileMethodName) +
                ", syncBody=" + HasSyncBodyMember;
        }

        private static MethodInfo FindMethod(Type type, string name, params Type[] parameterTypes)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            return type.GetMethod(name, All, null, parameterTypes, null);
        }

        private static FieldInfo FindStringField(Type type, string name)
        {
            var field = type?.GetField(name, All);
            return field != null && field.FieldType == typeof(string) ? field : null;
        }

        private static bool ReadBool(PropertyInfo property)
        {
            if (property == null) return false;
            try { return property.GetValue(null, null) is bool value && value; }
            catch { return false; }
        }

        private static bool? ReadBoolMember(PropertyInfo prop, FieldInfo field)
        {
            try
            {
                if (prop != null && prop.CanRead && prop.GetValue(null, null) is bool pv) return pv;
                if (field != null && field.GetValue(null) is bool fv) return fv;
            }
            catch { }
            return null;
        }

        private static string ReadString(FieldInfo field)
        {
            if (field == null) return null;
            try { return field.GetValue(null) as string; }
            catch { return null; }
        }

        private static void Warn(string message)
        {
            CharacterLibPlugin.Log?.LogWarning("[CUCharacterLib][TogetherCompat] " + message);
        }
    }
}
