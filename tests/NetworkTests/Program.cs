using System;
using System.Linq;
using CUCharacterLib;
using CUCoreLib.Networking;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static CUCoreLib.Networking.MultiplayerApi;
using static CUCoreLib.Networking.MultiplayerBridge;

const string Select = "cucharacterlib.select", State = "cucharacterlib.state", Hello = "cucharacterlib.hello";
const uint Peer = 7;
int checks = 0, failures = 0;
void Check(bool ok, string message)
{
    checks++;
    if (ok) return;
    failures++;
    Console.Error.WriteLine("FAIL " + message);
}

void Advance(int seconds)
{
    for (int i = 0; i < seconds * 4; i++)
    {
        Time.unscaledTime += 0.25f;
        CharacterNetwork.Tick();
    }
}

Body Bind(uint id, Body body)
{
    Players[id].Body = body;
    Owners[body] = id;
    return body;
}

void Start(bool host)
{
    IsRunning = false;
    Advance(1);
    Players.Clear();
    Owners.Clear();
    Broadcasts.Clear();
    Sent.Clear();
    Replies.Clear();
    CharacterSession.LocalId = CharacterMenu.SelectedId = null;
    TogetherCompat.SnapshotAvailable = true;
    PlayerCamera.main.body = Local = null;
    IsServer = IsHost = host;
    Players[Peer] = new Player();
    if (host)
    {
        Players[0] = new Player();
        Local = Bind(0, new Body { name = "host" });
    }
    IsRunning = true;
    Advance(1);
}

void ReceiveChoice(string id = "custom", bool clear = false) =>
    Server[Select](Peer, new JObject { ["id"] = id, ["explicitClear"] = clear, ["menuChoice"] = id.Length > 0 });
void ReceiveState(string instance, uint owner = Peer) =>
    Client[State](new JObject { ["clientId"] = owner, ["id"] = "custom", ["instanceId"] = instance });
int Selections() => Sent.Count(m => m.Channel == Select && (string)m.Data["id"] == "custom");

CharacterNetwork.Initialize();
Start(host: true);
ReceiveChoice();
Advance(6);
Server[Hello](Peer, new JObject());
Check(Replies.Any(r => r.Target == Peer && (uint)r.Data["clientId"] == Peer && (string)r.Data["id"] == "custom"),
    "online peer without a body survives multiple discovery passes");
Broadcasts.Clear();
var spawned = Bind(Peer, new Body());
Advance(1);
Check(spawned.Identity is { CharacterId: "custom", SelectionRecorded: true },
    "the original menu choice applies on spawn without a second select");
Check(Broadcasts.Any(s => (uint)s["clientId"] == Peer && (string)s["id"] == "custom" &&
    !string.IsNullOrEmpty((string)s["instanceId"]) && (string)s["instanceId"] == spawned.Identity?.InstanceId),
    "late spawn broadcasts the authoritative instance");

Start(host: true);
var active = Bind(Peer, new Body());
ReceiveChoice();
var original = active.Identity;
ReceiveChoice("");
Check(original != null && active.Identity == original, "implicit empty selection preserves existing identity");
ReceiveChoice("", clear: true);
Check(active.Identity == null, "explicit empty selection clears identity");

Start(host: true);
ReceiveChoice();
TogetherCompat.SnapshotAvailable = false;
Advance(4);
TogetherCompat.SnapshotAvailable = true;
var afterOutage = Bind(Peer, new Body());
Advance(3);
Check(afterOutage.Identity?.CharacterId == "custom", "failed roster lookup is not proof of disconnection");

// Removal with no other remote body, and replacement between two network ticks.
foreach (bool immediate in new[] { false, true })
{
    Start(host: true);
    ReceiveChoice();
    Players.Remove(Peer);
    if (!immediate) Advance(4);
    Players[Peer] = new Player();
    var replacement = Bind(Peer, new Body());
    Advance(3);
    Check(replacement.Identity == null && !CharacterNetwork.HasPendingMenuChoiceForBody(replacement),
        immediate ? "same-tick ID reuse cannot inherit a choice" : "disconnected peer leaves no pending choice");
    ReceiveChoice();
    Check(replacement.Identity?.CharacterId == "custom", "replacement can select its own character");
}

Start(host: true);
var loaded = Bind(Peer, new Body { Identity = new CharacterIdentity
{
    CharacterId = "saved", InstanceId = "existing", RestoredFromSave = true
} });
ReceiveChoice();
Check(loaded.Identity is { CharacterId: "saved", InstanceId: "existing" }, "restored identity wins over menu choice");

Start(host: false);
CharacterRegistry.TryGet("custom", out var definition);
CharacterMenu.SelectedId = CharacterSession.LocalId = definition.Id;
CharacterNetwork.NotifyLocalSelectionChanged(definition);
Advance(2);
Check(Selections() > 0, "send initial menu choice before a body exists");
int initial = Selections();
Local = new Body { Identity = new CharacterIdentity { CharacterId = "custom" } };
Advance(12);
Owners[Local] = Peer;
Advance(4);
Players[Peer].Body = new Body();
Advance(4);
Local.SyncReady = false;
Players[Peer].Body = Local;
Advance(4);
Check(Selections() == initial, "missing mapping, one-sided mapping and unready sync body do not consume retries");
Local.SyncReady = true;
Advance(3);
Check(Selections() > initial, "retry when the local body becomes fully mapped");
int pending = Selections();
ReceiveState("unrelated", Peer + 1);
ReceiveState(null);
Advance(3);
Check(Selections() > pending, "echo without an instance is not confirmation");
ReceiveState("host-instance");
Check(Local.Identity?.InstanceId == "host-instance", "matching owner state binds the host instance");
int confirmed = Sent.Count;
Advance(12);
Check(Sent.Count == confirmed, "confirmed owner stops sending selections and hello requests");

Console.WriteLine($"NetworkTests: {checks - failures}/{checks} passed");
return failures == 0 ? 0 : 1;
