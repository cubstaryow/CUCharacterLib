using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using CUCoreLib.Networking;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace CUCharacterLib
{
    /// <summary>
    /// Best-effort multiplayer sync on top of CCL's MultiplayerBridge.
    /// The template species is still what Together syncs; the custom character id rides a CCL channel.
    /// Local identity is also re-applied every tick because Together recreates client bodies after a world join.
    /// </summary>
    internal static class CharacterNetwork
    {
        private const string SelectChannel = "cucharacterlib.select";
        private const string StateChannel = "cucharacterlib.state";
        private const string HelloChannel = "cucharacterlib.hello";

        private static readonly Dictionary<uint, string> Assignments = new Dictionary<uint, string>();
        private static readonly Dictionary<uint, string> PendingChoices = new Dictionary<uint, string>();
        private static readonly Dictionary<uint, string> InstanceIds = new Dictionary<uint, string>();
        private sealed class PendingRestore
        {
            internal Body Body;
            internal float ExpiresAt;
        }

        private const float PendingRestoreLifetime = 60f;
        private static readonly List<PendingRestore> PendingRestoredBodies = new List<PendingRestore>();
        private static readonly List<KeyValuePair<uint, string>> AssignmentBuffer = new List<KeyValuePair<uint, string>>();
        private static bool _initialized;
        private static bool _wasRunning;
        private static string _lastSentLocal;
        private static bool _hostAnnounced;
        private static string _lastHostId;
        private static bool _helloSent;
        private static Body _helloBody;
        private static int _ownerRetries;
        // null = no outstanding choice. An empty string is an explicit return to vanilla.
        private static string _pendingLocal;
        private const int OwnerAttempts = 6;
        private static bool _ownerReady;
        private static readonly HashSet<uint> RestoredAssignments = new HashSet<uint>();
        private static readonly Dictionary<uint, object> AssignmentOwners = new Dictionary<uint, object>();
        private static readonly Dictionary<uint, object> ServerPlayers = new Dictionary<uint, object>();
        private static float _nextTick;
        private static float _nextLocalTick;
        private static float _nextHello;
        private static float _nextFailureLog;
        private static float _nextDiscovery;
        private static int _lastNetState = -1;
        private static readonly List<uint> StaleClients = new List<uint>();
        private delegate bool ResolveLocal(out Body body);
        private static ResolveLocal _resolveLocal;
        private static Func<List<KeyValuePair<string, Body>>> _players;

        private static MethodInfo _tryGetBodyMethod;
        private static MethodInfo _tryGetClientIdMethod;
        private static MethodInfo _enumeratePlayersMethod;
        private delegate bool TryGetBodyDelegate(uint clientId, out Body body);
        private delegate bool TryGetClientIdDelegate(Body body, out uint clientId);
        private static TryGetBodyDelegate _tryGetBodyFast;
        private static TryGetClientIdDelegate _tryGetClientIdFast;
        internal static void InitializeBodySync(Assembly mp)
        {
            // Delegated to TogetherCompat.
        }

        internal static bool HasSyncBody(Body body)
        {
            return TogetherCompat.HasSyncBody(body);
        }

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                MultiplayerBridge.RegisterServerHandler(SelectChannel, OnSelectFromClient);
                MultiplayerBridge.RegisterServerHandler(HelloChannel, OnHelloFromClient);
                MultiplayerBridge.RegisterClientHandler(StateChannel, OnStateFromServer);

                var api = typeof(MultiplayerApi);
                var local = api.GetMethod("TryResolveLocalPlayerBody", BindingFlags.NonPublic | BindingFlags.Static);
                if (local != null)
                    _resolveLocal = Delegate.CreateDelegate(typeof(ResolveLocal), local, false) as ResolveLocal;
                _tryGetBodyMethod = api.GetMethod("TryGetBodyFromClientId",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                _tryGetClientIdMethod = api.GetMethod("TryGetClientIdFromBody",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                _enumeratePlayersMethod = api.GetMethod("EnumeratePlayers",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (_enumeratePlayersMethod != null)
                    _players = Delegate.CreateDelegate(typeof(Func<List<KeyValuePair<string, Body>>>), _enumeratePlayersMethod, false)
                        as Func<List<KeyValuePair<string, Body>>>;
                if (_tryGetBodyMethod != null)
                    try { _tryGetBodyFast = (TryGetBodyDelegate)Delegate.CreateDelegate(typeof(TryGetBodyDelegate), _tryGetBodyMethod); } catch { }
                if (_tryGetClientIdMethod != null)
                    try { _tryGetClientIdFast = (TryGetClientIdDelegate)Delegate.CreateDelegate(typeof(TryGetClientIdDelegate), _tryGetClientIdMethod); } catch { }

                if (_tryGetBodyMethod == null || _tryGetClientIdMethod == null)
                {
                    Warn("CCL internal player/body helpers were not found; multiplayer sync will stay inactive.");
                }
                else
                {
                    Log("CCL network handlers registered.");
                }
            }
            catch (Exception ex)
            {
                Warn("network initialization failed: " + ex);
            }
        }

        internal static void NotifyLocalSelectionChanged(CharacterDefinition definition)
        {
            if (!IsRunning) return;
            if (MultiplayerBridge.IsServer) { _hostAnnounced = false; return; }
            _pendingLocal = definition?.Id ?? string.Empty;
            _lastSentLocal = null;
            _ownerRetries = OwnerAttempts;
            _nextHello = 0;
        }

        internal static void NotifyBodyRestored(Body body)
        {
            if (body == null || (IsRunning && !MultiplayerBridge.IsServer)) return;
            for (int i = 0; i < PendingRestoredBodies.Count; i++)
                if (ReferenceEquals(PendingRestoredBodies[i].Body, body)) return;
            PendingRestoredBodies.Add(new PendingRestore { Body = body, ExpiresAt = Time.unscaledTime + PendingRestoreLifetime });
        }

        internal static void Tick()
        {
            if (!_initialized) return;
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextLocalTick) return;
                _nextLocalTick = now + 0.25f;
                bool available = MultiplayerBridge.IsAvailable;
                bool running = available && MultiplayerBridge.IsRunning;
                LogNetState(available, running);
                if (!running)
                {
                    if (_wasRunning) ResetSession();
                    _wasRunning = false;
                    CharacterRuntime.RefreshLocalBody();
                    return;
                }

                // Consume save results before local refresh or an old menu selection can replace them.
                if (PendingRestoredBodies.Count != 0 && MultiplayerBridge.IsServer) ProcessPendingRestoredBodies();
                CharacterRuntime.RefreshLocalBody();
                if (now < _nextTick) return;
                _nextTick = Time.unscaledTime + 0.5f;

                if (!_wasRunning)
                {
                    _wasRunning = true;
                    _lastSentLocal = null;
                    _hostAnnounced = false;
                    _helloSent = false;
                    _nextHello = 0f;
                }

                CharacterRuntime.TryGetLocalBody(out var localBody);
                string localId = CharacterSession.LocalId;
                if (string.IsNullOrEmpty(localId)) localId = CharacterRuntime.GetIdentityId(localBody);
                if (string.IsNullOrEmpty(localId)) localId = string.Empty;

                bool isServer = MultiplayerBridge.IsServer;
                if (isServer)
                {
                    // Together creates ScavPlayer before Body. Check session ownership *before*
                    // applying any previous assignment, even when an ID was reused in one tick.
                    PruneServerAssignments();
                    uint localClientId;
                    if (MultiplayerBridge.IsHost && localBody != null && TryGetClientId(localBody, out localClientId))
                    {
                        if (!_hostAnnounced || !string.Equals(localId, _lastHostId, StringComparison.Ordinal))
                        {
                            _hostAnnounced = true;
                            _lastHostId = localId;
                            Assignments[localClientId] = localId;
                            RecordServerOwner(localClientId);
                            ApplyAssignment(localClientId, localId, applyStats: true, localBody);
                            BroadcastState(localClientId, localId);
                            Log("host announced character '" + localId + "' for client " + localClientId + ".");
                        }
                    }

                    foreach (var pair in SnapshotAssignments())
                    {
                        ApplyAssignment(pair.Key, pair.Value, applyStats: true, localBody);
                    }

                    if (Time.unscaledTime >= _nextDiscovery)
                    {
                        _nextDiscovery = Time.unscaledTime + 2f;
                        DiscoverServerIdentities();
                    }
                }
                else
                {
                    foreach (var pair in SnapshotAssignments())
                        ApplyAssignment(pair.Key, pair.Value, applyStats: false, localBody);
                    SyncLocalChoice(localBody, CharacterSession.LocalId ?? localId, now);
                    CharacterStates.MaybeRequestSync(localBody);
                }
            }
            catch (Exception ex)
            {
                Warn("tick failed: " + ex);
            }
        }

        private static void SyncLocalChoice(Body localBody, string localId, float now)
        {
            if (!MultiplayerBridge.IsConnected) return;
            if (!ReferenceEquals(localBody, _helloBody))
            {
                _helloBody = localBody;
                _ownerReady = false;
                _ownerRetries = OwnerAttempts;
            }

            // Send once in the lobby so Together can use the physical template. A successful
            // SendToServer only means queued, never that the host has applied the identity.
            string choice = _pendingLocal ?? localId ?? string.Empty;
            bool explicitClear = _pendingLocal == string.Empty;
            bool sent = false;
            if ((choice.Length != 0 || explicitClear) && _lastSentLocal != choice &&
                SendSelectionToServer(choice, explicitClear))
            {
                _lastSentLocal = choice;
                sent = true;
            }

            bool waiting = _pendingLocal != null || (localBody != null &&
                (!CharacterIdentity.TryGetActive(localBody, out var identity) ||
                 string.IsNullOrEmpty(identity.InstanceId)));
            bool ready = waiting && _ownerRetries > 0 && CharacterRuntime.IsBodySyncReady(localBody) &&
                TryGetClientId(localBody, out uint owner) && owner != 0 &&
                TryGetBody(owner, out var mapped) && mapped == localBody;
            if (ready && !_ownerReady) _nextHello = now;
            _ownerReady = ready;
            if ((_helloSent && !ready) || now < _nextHello) return;

            if (ready)
            {
                if (!sent && (choice.Length != 0 || explicitClear) && SendSelectionToServer(choice, explicitClear))
                    _lastSentLocal = choice;
                _ownerRetries--;
                if (_ownerRetries == 0 && choice.Length > 0)
                    Warn("last identity retry for '" + choice + "'; waiting for host instance.");
            }
            _nextHello = now + (ready && _ownerRetries < 3 ? 5f : 2f);
            if (MultiplayerBridge.SendToServer(HelloChannel, new JObject { ["ownerOnly"] = _helloSent }))
            {
                _helloSent = true;
                Log("sent state request to host.");
            }
            else LogSendFailure("hello");
        }

        private static void LogNetState(bool available, bool running)
        {
            bool server = available && MultiplayerBridge.IsServer;
            bool client = available && MultiplayerBridge.IsClient;
            bool connected = available && MultiplayerBridge.IsConnected;
            int flags = (available ? 1 : 0) | (running ? 2 : 0) | (server ? 4 : 0) |
                        (client ? 8 : 0) | (connected ? 16 : 0);
            if (flags == _lastNetState) return;
            _lastNetState = flags;
            string state = "available=" + available + ", running=" + running + ", server=" + server + ", client=" + client + ", connected=" + connected;
            Log("network state: " + state + ".");
        }

        private static List<KeyValuePair<uint, string>> SnapshotAssignments()
        {
            AssignmentBuffer.Clear();
            foreach (var pair in Assignments) AssignmentBuffer.Add(pair);
            return AssignmentBuffer;
        }

        private static void ResetSession()
        {
            Assignments.Clear();
            PendingChoices.Clear();
            InstanceIds.Clear();
            RestoredAssignments.Clear();
            AssignmentOwners.Clear();
            ServerPlayers.Clear();
            PendingRestoredBodies.Clear();
            CharacterStates.ResetSessionSync();
            CharacterRegistry.EndRemoteSession();
            CharacterSaveCompat.ClearParkedSession();
            _lastSentLocal = null;
            _pendingLocal = null;
            _ownerReady = false;
            _hostAnnounced = false;
            _lastHostId = null;
            _helloSent = false;
            _helloBody = null;
            _ownerRetries = 0;
            _nextHello = 0f;
            _nextDiscovery = 0f;
        }

        private static void ProcessPendingRestoredBodies()
        {
            if (PendingRestoredBodies.Count == 0) return;
            for (int i = PendingRestoredBodies.Count - 1; i >= 0; i--)
            {
                var pending = PendingRestoredBodies[i];
                var body = pending.Body;
                if (body == null || Time.unscaledTime > pending.ExpiresAt)
                {
                    PendingRestoredBodies.RemoveAt(i);
                    continue;
                }

                // A vanilla slot also supersedes the previous assignment for this player.
                string id = CharacterRuntime.GetIdentityId(body) ?? string.Empty;
                uint clientId;
                if (!CharacterRuntime.IsBodySyncReady(body) || !TryGetClientId(body, out clientId)) continue;
                if (clientId == 0)
                {
                    if (!MultiplayerBridge.IsHost || !CharacterRuntime.IsLocalBody(body)) continue;
                }
                else if (!TryGetBody(clientId, out var mapped) || mapped != body) continue;

                PendingRestoredBodies.RemoveAt(i);
                if (CharacterRuntime.IsLocalBody(body)) CharacterSession.LocalId = id.Length == 0 ? null : id;
                // Re-send even when the id is unchanged: the save may contain different ability state.
                PendingChoices.Remove(clientId);
                Assignments[clientId] = id;
                RestoredAssignments.Add(clientId);
                RecordServerOwner(clientId);
                BroadcastState(clientId, id, restored: true);
                Log("host synced restored character '" + id + "' for client " + clientId + ".");
            }
        }

        private static void RecordServerOwner(uint clientId)
        {
            if (TogetherCompat.TryGetServerPlayer(clientId, out var owner) && owner != null)
                AssignmentOwners[clientId] = owner;
        }

        private static void RemoveServerAssignment(uint clientId, string reason)
        {
            Assignments.Remove(clientId);
            PendingChoices.Remove(clientId);
            InstanceIds.Remove(clientId);
            AssignmentOwners.Remove(clientId);
            RestoredAssignments.Remove(clientId);
            Log("host pruned " + reason + " " + clientId + " from character assignments.");
        }

        private static void PruneIfOwnerChanged(uint clientId)
        {
            if (AssignmentOwners.TryGetValue(clientId, out var recorded) && recorded != null &&
                TogetherCompat.TryGetServerPlayer(clientId, out var current) &&
                !ReferenceEquals(recorded, current))
            {
                RemoveServerAssignment(clientId, "replaced client");
            }
        }

        private static bool IsSameServerOwner(uint clientId)
        {
            return ServerPlayers.TryGetValue(clientId, out var current) && current != null &&
                (!AssignmentOwners.TryGetValue(clientId, out var recorded) || recorded == null ||
                 ReferenceEquals(recorded, current));
        }

        private static void PruneServerAssignments()
        {
            if (Assignments.Count == 0 && PendingChoices.Count == 0 &&
                AssignmentOwners.Count == 0 && RestoredAssignments.Count == 0)
                return;
            // Failed roster lookup is never proof of disconnect.
            if (!TogetherCompat.TrySnapshotServerPlayers(ServerPlayers)) return;
            try
            {
                StaleClients.Clear();
                foreach (var key in Assignments.Keys)
                    if (!IsSameServerOwner(key) && !StaleClients.Contains(key)) StaleClients.Add(key);
                foreach (var key in PendingChoices.Keys)
                    if (!IsSameServerOwner(key) && !StaleClients.Contains(key)) StaleClients.Add(key);
                foreach (var key in AssignmentOwners.Keys)
                    if (!IsSameServerOwner(key) && !StaleClients.Contains(key)) StaleClients.Add(key);
                foreach (var key in RestoredAssignments)
                    if (!IsSameServerOwner(key) && !StaleClients.Contains(key)) StaleClients.Add(key);
                for (int i = 0; i < StaleClients.Count; i++)
                    RemoveServerAssignment(StaleClients[i], "offline client");
                foreach (var key in Assignments.Keys)
                    if (!AssignmentOwners.ContainsKey(key) && ServerPlayers.TryGetValue(key, out var current) && current != null)
                        AssignmentOwners[key] = current;
            }
            finally
            {
                ServerPlayers.Clear();
                StaleClients.Clear();
            }
        }

        private static void DiscoverServerIdentities()
        {
            if (_enumeratePlayersMethod == null) return;
            try
            {
                foreach (var body in EnumerateBodies())
                {
                    if (body == null) continue;
                    uint clientId;
                    if (!TryGetClientId(body, out clientId)) continue;
                    string id = CharacterRuntime.GetIdentityId(body);
                    if (string.IsNullOrEmpty(id))
                    {
                        CharacterSaveCompat.TryResumeParkedBody(body);
                        id = CharacterRuntime.GetIdentityId(body);
                    }
                    if (string.IsNullOrEmpty(id)) continue;
                    if (CharacterIdentity.TryGetActive(body, out var active) && active.RestoredFromSave)
                        RestoredAssignments.Add(clientId);
                    CharacterSaveCompat.RememberActiveBody(body);

                    string existing;
                    if (Assignments.TryGetValue(clientId, out existing) && string.Equals(existing, id, StringComparison.Ordinal)) continue;
                    Assignments[clientId] = id;
                    RecordServerOwner(clientId);
                    BroadcastState(clientId, id);
                    Log("host discovered character '" + id + "' on body '" + body.name + "' for client " + clientId + ".");
                }
            }
            catch (Exception ex)
            {
                Warn("DiscoverServerIdentities failed: " + ex.GetBaseException().Message);
            }
        }

        private static bool SendSelectionToServer(string id, bool explicitClear)
        {
            if (!IsRunning || MultiplayerBridge.IsServer) return false;
            bool ok = MultiplayerBridge.SendToServer(SelectChannel, new JObject
            {
                ["id"] = id ?? string.Empty, ["explicitClear"] = explicitClear,
                ["menuChoice"] = !string.IsNullOrEmpty(id) && id == CharacterMenu.SelectedId
            });
            if (ok) Log("sent selection to host: '" + id + "'" + (explicitClear ? " (explicit clear)" : "") + ".");
            else LogSendFailure("selection '" + id + "'");
            return ok;
        }

        private static void LogSendFailure(string what)
        {
            if (Time.unscaledTime < _nextFailureLog) return;
            _nextFailureLog = Time.unscaledTime + 5f;
            Warn("failed to send " + what + " (available=" + MultiplayerBridge.IsAvailable +
                 ", client=" + MultiplayerBridge.IsClient + ", connected=" + MultiplayerBridge.IsConnected +
                 ", running=" + MultiplayerBridge.IsRunning + ").");
        }

        internal static void ClearServerAssignmentsForMenu()
        {
            if (MultiplayerBridge.IsRunning && !MultiplayerBridge.IsServer) return;
            Assignments.Clear();
            PendingChoices.Clear();
            InstanceIds.Clear();
            RestoredAssignments.Clear();
            AssignmentOwners.Clear();
            ServerPlayers.Clear();
            PendingRestoredBodies.Clear();
            _hostAnnounced = false;
            _lastHostId = null;
        }

        internal static void OnTogetherSpeciesRebuilt()
        {
            try
            {
                CharacterRuntime.RefreshLocalBody();
                if (!MultiplayerBridge.IsRunning || MultiplayerBridge.IsServer) return;
                CharacterRuntime.TryGetLocalBody(out var localBody);
                foreach (var pair in SnapshotAssignments())
                    ApplyAssignment(pair.Key, pair.Value, applyStats: false, localBody);
            }
            catch (Exception ex)
            {
                Warn("OnTogetherSpeciesRebuilt failed: " + ex.GetBaseException().Message);
            }
        }

        private static JToken OnSelectFromClient(uint sender, JToken payload)
        {
            if (!MultiplayerBridge.IsServer) return new JObject { ["ok"] = false };
            PruneIfOwnerChanged(sender);
            string id = payload != null ? (payload.Value<string>("id") ?? string.Empty) : string.Empty;
            bool explicitClear = payload != null && payload.Value<bool?>("explicitClear") == true;
            ProcessPendingRestoredBodies();
            if (!(explicitClear && id.Length == 0) && TryGetBody(sender, out var loaded) &&
                CharacterIdentity.TryGetActive(loaded, out var identity) && identity.RestoredFromSave &&
                !string.Equals(id, identity.CharacterId, StringComparison.OrdinalIgnoreCase))
            {
                // Menu selection can arrive after the host restored a different saved character.
                Assignments[sender] = identity.CharacterId;
                RestoredAssignments.Add(sender);
                RecordServerOwner(sender);
                MultiplayerBridge.SendToClient(sender, StateChannel, MakeState(sender, identity.CharacterId));
                return new JObject { ["ok"] = true, ["kept"] = identity.CharacterId };
            }
            if (!(explicitClear && id.Length == 0) && RestoredAssignments.Contains(sender) &&
                Assignments.TryGetValue(sender, out var restoredId) &&
                !string.Equals(id, restoredId, StringComparison.OrdinalIgnoreCase))
            {
                MultiplayerBridge.SendToClient(sender, StateChannel, MakeState(sender, restoredId));
                return new JObject { ["ok"] = true, ["kept"] = restoredId };
            }
            string existing;
            if (id.Length == 0 && !explicitClear && Assignments.TryGetValue(sender, out existing) && !string.IsNullOrEmpty(existing))
            {
                // Join/menu initialisation may briefly report an empty local id before Hello/State completes.
                // Never let that implicit empty value overwrite a character restored by the host.
                Log("host ignored implicit empty selection from client " + sender + "; keeping '" + existing + "'.");
                MultiplayerBridge.SendToClient(sender, StateChannel, MakeState(sender, existing));
                return new JObject { ["ok"] = true, ["kept"] = existing };
            }
            if (id.Length > 0 && !CharacterRegistry.TryGet(id, out _))
            {
                Warn("client " + sender + " requested unknown character '" + id + "'; falling back to template species.");
                id = string.Empty;
            }
            PendingChoices.Remove(sender);
            if (id.Length == 0 && explicitClear)
            {
                RestoredAssignments.Remove(sender);
                if (TryGetBody(sender, out var clearedBody))
                    CharacterSaveCompat.ForgetParkedBody(clearedBody);
            }
            if (id.Length > 0 && (payload as JObject)?["menuChoice"]?.Type == JTokenType.Boolean &&
                payload.Value<bool>("menuChoice")) PendingChoices[sender] = id;
            if (id.Length > 0 && CharacterRegistry.TryGet(id, out var selectedDef) &&
                CharacterRegistry.TryGetTemplate(selectedDef, out int selectedTpl))
            {
                TogetherCompat.TrySetServerLobbySpecies(sender, selectedTpl);
            }
            Assignments[sender] = id;
            RecordServerOwner(sender);
            ApplyAssignment(sender, id, applyStats: true);
            BroadcastState(sender, id);
            Log("host accepted character '" + id + "' for client " + sender + ".");
            return new JObject { ["ok"] = true };
        }

        private static JToken OnHelloFromClient(uint sender, JToken payload)
        {
            if (!MultiplayerBridge.IsServer) return new JObject { ["ok"] = false };
            PruneIfOwnerChanged(sender);
            if (TryGetBody(sender, out var senderBody) && !CharacterRuntime.TryGetId(senderBody, out _))
                CharacterSaveCompat.TryResumeParkedBody(senderBody);
            ProcessPendingRestoredBodies();
            if ((payload as JObject)?.Value<bool?>("ownerOnly") == true)
            {
                if (TryGetBody(sender, out var owner) && CharacterRuntime.TryGetId(owner, out var id))
                    MultiplayerBridge.SendToClient(sender, StateChannel, MakeState(sender, id));
                return new JObject { ["ok"] = true };
            }
            foreach (var pair in SnapshotAssignments())
            {
                MultiplayerBridge.SendToClient(sender, StateChannel, MakeState(pair.Key, pair.Value));
            }
            Log("sent " + Assignments.Count + " character assignment(s) to client " + sender + ".");
            return new JObject { ["ok"] = true };
        }

        private static void BroadcastState(uint clientId, string id, bool restored = false)
        {
            if (!MultiplayerBridge.IsServer) return;
            var state = MakeState(clientId, id);
            if (restored) state["restored"] = true;
            MultiplayerBridge.Broadcast(StateChannel, state, includeHost: false);
        }

        private static JObject MakeState(uint clientId, string id)
        {
            string instanceId = null;
            if (TryGetBody(clientId, out var owner) && CharacterIdentity.TryGetActive(owner, out var active) &&
                string.Equals(active.CharacterId, id, StringComparison.OrdinalIgnoreCase)) instanceId = active.InstanceId;
            string slotId = id ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(id) && CharacterRegistry.TryGet(id, out var definition) &&
                !string.IsNullOrWhiteSpace(definition.SlotId)) slotId = definition.SlotId;
            return new JObject
            {
                ["clientId"] = clientId,
                ["id"] = id ?? string.Empty,
                ["instanceId"] = instanceId,
                ["slotId"] = slotId
            };
        }

        private static void OnStateFromServer(JToken payload)
        {
            if (payload == null) return;
            try
            {
                // A listen host can have ID zero. A missing ID is never the host.
                if (!(payload.Value<uint?>("clientId") is uint clientId)) return;
                string id = payload.Value<string>("id") ?? string.Empty;
                Assignments[clientId] = id;
                InstanceIds[clientId] = payload.Value<string>("instanceId");
                ApplyAssignment(clientId, id, applyStats: false);
                if (payload.Value<bool?>("restored") == true && TryGetBody(clientId, out var body) &&
                    CharacterRuntime.IsLocalBody(body))
                {
                    CharacterStates.InvalidateSnapshot(body);
                    CharacterBoundItems.QueueEnsure(body);
                    if (CharacterRegistry.TryGet(id, out var definition)) CharacterRuntime.RefreshWoundView(definition, body);
                }
            }
            catch (Exception ex)
            {
                Warn("state receive failed: " + ex);
            }
        }

        private static void ApplyAssignment(uint clientId, string id, bool applyStats)
        {
            CharacterRuntime.TryGetLocalBody(out var localBody);
            ApplyAssignment(clientId, id, applyStats, localBody);
        }

        private static void ConfirmLocalClientState(bool isLocal, Body body, string id)
        {
            if (!isLocal || MultiplayerBridge.IsServer) return;
            if (string.IsNullOrEmpty(id))
            {
                _pendingLocal = null;
                _lastSentLocal = string.Empty;
                return;
            }
            if (CharacterIdentity.TryGetActive(body, out var active) && !string.IsNullOrEmpty(active.InstanceId))
            {
                _pendingLocal = null;
                _lastSentLocal = id;
            }
        }

        private static void ApplyAssignment(uint clientId, string id, bool applyStats, Body localBody)
        {
            Body body;
            if (!TryGetBody(clientId, out body) || body == null) return;
            bool isLocal = body == localBody;
            if (isLocal) CharacterSession.LocalId = string.IsNullOrEmpty(id) ? null : id;

            if (string.IsNullOrEmpty(id))
            {
                if (CharacterRuntime.TryGetId(body, out _)) CharacterRuntime.Clear(body);
                ConfirmLocalClientState(isLocal, body, id);
                return;
            }

            if (!CharacterRegistry.TryGet(id, out var definition))
            {
                if (CharacterRuntime.TryGetId(body, out _)) CharacterRuntime.Clear(body);
                Warn("character '" + id + "' is not registered on this peer; keeping template species.");
                return;
            }

            bool rebuiltTemplate = false;
            if (applyStats && MultiplayerBridge.IsServer &&
                CharacterRegistry.TryGetTemplate(definition, out int template) &&
                body.charType != template)
            {
                if (TogetherCompat.TryEnsureServerPlayerTemplate(body, template, out var rebuiltBody) && rebuiltBody != null)
                {
                    body = rebuiltBody;
                    rebuiltTemplate = true;
                    CharacterRuntime.TryGetLocalBody(out localBody);
                    isLocal = body == localBody;
                }
            }

            // Consume a menu choice once, including when the body is already active.
            bool selected = applyStats && (isLocal ? id == CharacterMenu.SelectedId :
                PendingChoices.TryGetValue(clientId, out var choice) && choice == id);
            if (applyStats && PendingChoices.Count != 0) PendingChoices.Remove(clientId);
            if (CharacterRuntime.Is(body, definition.Id))
            {
                if (selected && CharacterIdentity.TryGetActive(body, out var existing) && !existing.RestoredFromSave)
                    existing.SelectionRecorded = true;
                ApplyRemoteInstance(clientId, body);
                ConfirmLocalClientState(isLocal, body, id);
                return;
            }

            bool fresh = CharacterRuntime.Apply(definition, body, applyStats, selected);
            ApplyRemoteInstance(clientId, body);
            ConfirmLocalClientState(isLocal, body, id);
            if (isLocal) CharacterRuntime.RefreshWoundView(definition, body);
            if (applyStats && MultiplayerBridge.IsServer && (fresh || rebuiltTemplate))
            {
                BroadcastState(clientId, id);
            }
            if (fresh)
            {
                Log("applied character '" + id + "' to body '" + body.name + "' (client " + clientId + ", stats=" + applyStats + ").");
            }
        }

        private static void ApplyRemoteInstance(uint clientId, Body body)
        {
            if (InstanceIds.TryGetValue(clientId, out var instanceId) && !string.IsNullOrEmpty(instanceId) &&
                CharacterIdentity.TryGetActive(body, out var active) && active.InstanceId != instanceId)
            {
                if (!string.IsNullOrEmpty(active.InstanceId) && !CharacterRuntime.IsAuthoritative())
                    CharacterStates.Clear(body);
                active.InstanceId = instanceId;
                CharacterStates.InvalidateSnapshot(body);
            }
        }

        private static bool TryGetBody(uint clientId, out Body body)
        {
            body = null;
            if (_tryGetBodyFast != null)
            {
                try { return _tryGetBodyFast(clientId, out body) && body != null; }
                catch (Exception ex) { Warn("TryGetBodyFromClientId failed: " + ex.GetBaseException().Message); return false; }
            }
            if (_tryGetBodyMethod == null) return false;
            try
            {
                object[] args = { clientId, null };
                if ((bool)_tryGetBodyMethod.Invoke(null, args))
                {
                    body = args[1] as Body;
                    return body != null;
                }
            }
            catch (Exception ex)
            {
                Warn("TryGetBodyFromClientId failed: " + ex.GetBaseException().Message);
            }
            return false;
        }

        internal static bool HasPendingMenuChoiceForBody(Body body)
        {
            return body != null && TryGetClientId(body, out var cid) && PendingChoices.ContainsKey(cid);
        }

        internal static bool TryResolveBody(uint clientId, out Body body)
        {
            return TryGetBody(clientId, out body);
        }

        internal static bool TryResolveClientId(Body body, out uint clientId)
        {
            return TryGetClientId(body, out clientId);
        }

        internal static bool TryResolveLocalBody(out Body body)
        {
            // CCL's public fallback reads the camera, which Together swaps during per-player loads.
            if (_resolveLocal != null && _resolveLocal(out body) && body != null) return true;
            body = null;
            if (CharacterSaveCompat.IsLoadingPlayer) return false;
            var main = PlayerCamera.main;
            body = main != null ? main.body : null;
            return body != null;
        }

        private static IEnumerable<Body> EnumerateBodies()
        {
            if (_players != null)
            {
                var players = _players();
                if (players != null)
                    foreach (var pair in players) yield return pair.Value;
                yield break;
            }
            if (_enumeratePlayersMethod?.Invoke(null, null) is IEnumerable entries)
                foreach (var entry in entries)
                    if (entry != null) yield return entry.GetType().GetProperty("Value")?.GetValue(entry, null) as Body;
        }

        internal static List<Body> SnapshotPlayerBodies()
        {
            var result = new List<Body>();
            try
            {
                if (CharacterRuntime.TryGetLocalBody(out var local)) result.Add(local);
                foreach (var body in EnumerateBodies())
                    if (body != null && !result.Contains(body)) result.Add(body);
            }
            catch (Exception ex)
            {
                Warn("SnapshotPlayerBodies failed: " + ex.GetBaseException().Message);
            }
            return result;
        }

        private static bool TryGetClientId(Body body, out uint clientId)
        {
            clientId = 0u;
            if (_tryGetClientIdFast != null)
            {
                if (body == null) return false;
                try { return _tryGetClientIdFast(body, out clientId); }
                catch (Exception ex) { Warn("TryGetClientIdFromBody failed: " + ex.GetBaseException().Message); return false; }
            }
            if (_tryGetClientIdMethod == null || body == null) return false;
            try
            {
                object[] args = { body, null };
                if ((bool)_tryGetClientIdMethod.Invoke(null, args))
                {
                    clientId = (uint)args[1];
                    return true;
                }
            }
            catch (Exception ex)
            {
                Warn("TryGetClientIdFromBody failed: " + ex.GetBaseException().Message);
            }
            return false;
        }

        private static bool IsRunning
        {
            get { return MultiplayerBridge.IsAvailable && MultiplayerBridge.IsRunning; }
        }

        private static void Log(string message)
        {
            CharacterLibPlugin.Log?.LogInfo("[CUCharacterLib][MP] " + message);
        }

        private static void Warn(string message)
        {
            CharacterLibPlugin.Log?.LogWarning("[CUCharacterLib][MP] " + message);
        }
    }
}
