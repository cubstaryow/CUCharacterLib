using System;
using System.Collections.Generic;
using CUCharacterLib;
using CUCoreLib.Networking;
using Newtonsoft.Json.Linq;

sealed class Body
{
    public string name = "test";
    public int charType;
    public bool SyncReady = true;
    public CharacterIdentity Identity;
}

sealed class PlayerCamera
{
    public static readonly PlayerCamera main = new();
    public Body body;
}

namespace UnityEngine
{
    static class Time { public static float unscaledTime; }
}

namespace CUCoreLib.Networking
{
    // A connected player can exist before either body mapping is ready.
    sealed class Player { public Body Body; }

    static class MultiplayerApi
    {
        public static readonly Dictionary<uint, Player> Players = new();
        public static readonly Dictionary<Body, uint> Owners = new();
        public static Body Local;

        private static bool TryResolveLocalPlayerBody(out Body body) => (body = Local) != null;
        internal static bool TryGetBodyFromClientId(uint id, out Body body)
        {
            body = Players.TryGetValue(id, out var player) ? player.Body : null;
            return body != null;
        }
        internal static bool TryGetClientIdFromBody(Body body, out uint id) => Owners.TryGetValue(body, out id);
        internal static List<KeyValuePair<string, Body>> EnumeratePlayers()
        {
            var result = new List<KeyValuePair<string, Body>>();
            foreach (var player in Players.Values)
                if (player.Body != null) result.Add(new(player.Body.name, player.Body));
            return result;
        }
    }

    static class MultiplayerBridge
    {
        public static bool IsRunning, IsServer, IsHost;
        public static bool IsAvailable => true;
        public static bool IsClient => IsRunning && !IsServer;
        public static bool IsConnected => IsRunning;
        public static readonly Dictionary<string, Func<uint, JToken, JToken>> Server = new();
        public static readonly Dictionary<string, Action<JToken>> Client = new();
        public static readonly List<(string Channel, JObject Data)> Sent = new();
        public static readonly List<JObject> Broadcasts = new();
        public static readonly List<(uint Target, JObject Data)> Replies = new();
        public static void RegisterServerHandler(string channel, Func<uint, JToken, JToken> receive) => Server.Add(channel, receive);
        public static void RegisterClientHandler(string channel, Action<JToken> receive) => Client.Add(channel, receive);

        // CCL event success only records local dispatch. Delivery is controlled separately.
        public static bool SendToServer(string channel, JObject data)
        {
            Sent.Add((channel, (JObject)data.DeepClone()));
            return true;
        }
        public static bool SendToClient(uint id, string channel, JObject data)
        {
            Replies.Add((id, (JObject)data.DeepClone()));
            return true;
        }
        public static bool Broadcast(string channel, JObject data, bool includeHost)
        {
            Broadcasts.Add((JObject)data.DeepClone());
            return true;
        }
    }
}

namespace CUCharacterLib
{
    static class TogetherCompat
    {
        public static bool SnapshotAvailable = true;
        public static bool TrySnapshotServerPlayers(Dictionary<uint, object> players)
        {
            players.Clear();
            if (!SnapshotAvailable) return false;
            foreach (var pair in MultiplayerApi.Players) players.Add(pair.Key, pair.Value);
            return true;
        }
        public static bool TryGetServerPlayer(uint clientId, out object player)
        {
            bool found = MultiplayerApi.Players.TryGetValue(clientId, out var value);
            player = value;
            return found;
        }
        public static bool HasSyncBody(Body body) => body != null;
        public static bool TrySetServerLobbySpecies(uint id, int template) => true;
        public static bool TryEnsureServerPlayerTemplate(Body body, int template, out Body activeBody)
        {
            body.charType = template;
            activeBody = body;
            return true;
        }
    }

    sealed class CharacterIdentity
    {
        public string CharacterId, InstanceId;
        public bool RestoredFromSave, SelectionRecorded;
        public static bool TryGetActive(Body body, out CharacterIdentity active) => (active = body?.Identity) != null;
    }
    sealed class CharacterDefinition
    {
        public string Id;
        public string SlotId => Id;
    }
    static class CharacterRegistry
    {
        public static bool TryGet(string id, out CharacterDefinition definition)
        {
            definition = id is "custom" or "saved" ? new CharacterDefinition { Id = id } : null;
            return definition != null;
        }
        public static bool TryGetTemplate(CharacterDefinition definition, out int template) { template = 0; return true; }
        public static void EndRemoteSession() { }
    }
    static class CharacterRuntime
    {
        private static int _serial;
        public static bool TryGetLocalBody(out Body body) => CharacterNetwork.TryResolveLocalBody(out body);
        public static bool IsLocalBody(Body body) => TryGetLocalBody(out var local) && local == body;
        public static bool IsAuthoritative() => MultiplayerBridge.IsServer;
        public static bool IsBodySyncReady(Body body) => body?.SyncReady == true;
        public static string GetIdentityId(Body body) => body?.Identity?.CharacterId;
        public static bool TryGetId(Body body, out string id) => (id = GetIdentityId(body)) != null;
        public static bool Is(Body body, string id) => GetIdentityId(body) == id;
        public static void Clear(Body body) => body.Identity = null;
        public static bool Apply(CharacterDefinition definition, Body body, bool applyStats, bool selected)
        {
            body.Identity = new CharacterIdentity
            {
                CharacterId = definition.Id,
                InstanceId = IsAuthoritative() ? "host-" + ++_serial : null,
                SelectionRecorded = selected && IsAuthoritative()
            };
            return true;
        }
        public static void RefreshLocalBody() { }
        public static void RefreshWoundView(CharacterDefinition definition, Body body) { }
    }
    static class CharacterSession { public static string LocalId; }
    static class CharacterMenu { public static string SelectedId; }
    static class CharacterSaveCompat
    {
        public static bool IsLoadingPlayer => false;
        public static void ClearParkedSession() { }
        public static void ForgetParkedBody(Body body) { }
        public static void RememberActiveBody(Body body) { }
        public static bool TryResumeParkedBody(Body body) => false;
    }
    static class CharacterStates
    {
        public static void MaybeRequestSync(Body body) { }
        public static void ResetSessionSync() { }
        public static void InvalidateSnapshot(Body body) { }
        public static void Clear(Body body) { }
    }
    static class CharacterBoundItems { public static void QueueEnsure(Body body) { } }
    sealed class CharacterLibPlugin
    {
        public static readonly CharacterLibPlugin Log = new();
        public void LogInfo(string message) { }
        public void LogWarning(string message) => throw new InvalidOperationException(message);
    }
}
