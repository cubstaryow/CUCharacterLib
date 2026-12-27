using System;
using System.Collections.Generic;
using CUCoreLib.Networking;
using Newtonsoft.Json.Linq;

public sealed class Body
{
    public string Character = "test", Instance = "one";
    public float RunTime;
}

namespace UnityEngine
{
    static class Time
    {
        public static double timeAsDouble;
        public static float unscaledTime => (float)timeAsDouble;
    }
}

namespace CUCoreLib.Networking
{
    // Two separate bodies, one test process. Snapshots can arrive after newer pushes.
    static class MultiplayerBridge
    {
        public static bool IsRunning => true;
        public static bool IsServer;
        public static Action<JToken> Client;
        public static Func<uint, JToken, JToken> Server;
        public static JObject Push;
        public static void RegisterClientHandler(string channel, Action<JToken> handler) => Client = handler;
        public static void RegisterServerHandler(string channel, Func<uint, JToken, JToken> handler) => Server = handler;
        public static void SendToClient(uint id, string channel, JObject data) => Push = JObject.Parse(data.ToString());
    }

    static class MultiplayerApi
    {
        public static Action Deliver;
        public static bool RequestServer(string channel, JObject request, Action<JToken> receive)
        {
            MultiplayerBridge.IsServer = true;
            try
            {
                var result = JObject.Parse(MultiplayerBridge.Server(1, request).ToString());
                Deliver = () => receive(result);
                return true;
            }
            finally { MultiplayerBridge.IsServer = false; }
        }
    }
}

namespace CUCharacterLib
{
    static class CharacterRuntime
    {
        public static readonly Body Host = new() { RunTime = 3600 }, Local = new() { RunTime = 100 };
        public static bool IsMultiplayerActive => true;
        public static bool IsAuthoritative() => MultiplayerBridge.IsServer;
        public static bool Is(Body body, string id) => body.Character == id;
        public static bool IsLocalBody(Body body) => body == Local;
        public static bool TryGetLocalBody(out Body body) { body = Local; return true; }
        public static bool TryGetId(Body body, out string id) { id = body.Character; return true; }
        public static bool TryGetInstanceId(Body body, out string id) { id = body.Instance; return true; }
        public static bool TryGetClientIdForBody(Body body, out uint id) { id = 1; return body == Host; }
        public static bool TryResolveSender(uint id, out Body body) { body = Host; return id == 1; }
    }
    static class CharacterSkills
    {
        internal sealed class Cooldown
        {
            internal string Key;
            internal Func<Body, float> ExternalRemaining;
        }
        private static readonly List<Cooldown> Skills = new();
        internal static List<Cooldown> For(string id) => id == "test" ? Skills : null;
    }
    sealed class CharacterIdentity
    {
        internal object Effects;
        internal static bool TryGetActive(Body body, out CharacterIdentity identity) { identity = null; return false; }
    }
    static class CharacterEffects
    {
        internal const string StateKey = "effects";
        internal static JToken Capture(Body body, bool save) => null;
        internal static void Restore(Body body, JToken data) { }
    }
    static class CharacterChip { internal const string StateKey = "chip"; }
    static class CharacterAbilities { internal static void NotifyRestored(Body body) { } }
    sealed class CharacterLibPlugin
    {
        internal static CharacterLibPlugin Log => null;
        internal void LogInfo(string text) { }
        internal void LogWarning(string text) { }
    }
}
