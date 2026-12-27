using System;
using CUCharacterLib;
using CUCoreLib.Networking;
using Newtonsoft.Json.Linq;
using UnityEngine;
using static CUCharacterLib.CharacterRuntime;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

CharacterStates.Initialize();
var timer = new CharacterSkills.Cooldown
{
    Key = "summon",
    ExternalRemaining = body => Math.Max(0, ((float?)CharacterStates.Get(body, "end") ?? 0) - body.RunTime)
};
CharacterSkills.For("test").AddRange(new CharacterSkills.Cooldown[]
{
    new() { Key = "invalid", ExternalRemaining = _ => -1 },
    new() { Key = "infinite", ExternalRemaining = _ => float.PositiveInfinity },
    new() { Key = "nan", ExternalRemaining = _ => float.NaN },
    new() { Key = "local-only", ExternalRemaining = _ => throw new NotSupportedException() },
    new() { Key = "builtin" },
    timer
});

void Push(int? deadline)
{
    MultiplayerBridge.IsServer = true;
    MultiplayerBridge.Push = null;
    bool sent = deadline.HasValue ? CharacterStates.Set(Host, "end", deadline.Value) : CharacterStates.Remove(Host, "end");
    Check(sent && MultiplayerBridge.Push?["cooldowns"] is JObject { Count: 1 }, "bad callbacks must not interrupt a push");
    Check(!CooldownSync.TryRemaining(Local, timer, out _), "authority never applies a client estimate");
    MultiplayerBridge.IsServer = false;
    MultiplayerBridge.Client(MultiplayerBridge.Push);
}
bool Has(float expected) => CooldownSync.TryRemaining(Local, timer, out var seconds) && seconds == expected;
bool Missing() => !CooldownSync.TryRemaining(Local, timer, out _);

Time.timeAsDouble = 100;
Push(3600);
Check(timer.ExternalRemaining(Local) == 3500 && Has(0), "expired on host despite 3500 seconds of local clock skew");
Check(CharacterStates.CaptureForSave(Host).Count == 1 && (int)CharacterStates.Get(Local, "end") == 3600,
    "display samples never replace or enter saved state");
Push(3900);
Time.timeAsDouble += 60;
Check(Has(240), "client counts down from received simulation time");
Time.timeAsDouble += 250;
Check(Has(0), "countdown ends at zero");

CharacterStates.ResetSessionSync();
Check(Missing(), "disconnect discards samples");
Host.RunTime = 3750;
CharacterStates.MaybeRequestSync(Local);
MultiplayerApi.Deliver();
Check(Has(150), "reconnect obtains fresh remaining time from a full snapshot");
CharacterStates.InvalidateSnapshot(Local);
Check(Missing(), "invalidation clears previous samples");
CharacterStates.MaybeRequestSync(Local);
Push(7250);
MultiplayerApi.Deliver();
Check(Has(3500) && (int)CharacterStates.Get(Local, "end") == 7250, "late snapshot cannot undo a legitimate long timer");
Push(null);
Check(Has(0) && CharacterStates.Get(Local, "end") == null, "state removal resets the display");

var legacy = (JObject)MultiplayerBridge.Push.DeepClone();
legacy.Remove("cooldowns");
MultiplayerBridge.Client(legacy);
Check(Missing(), "old host falls back to local readout");
var malformed = (JObject)legacy.DeepClone();
malformed["cooldowns"] = JObject.Parse("{\"summon\":12345678901234567890123456789012345678901234567890}");
malformed["removed"] = false;
malformed["value"] = 123;
MultiplayerBridge.Client(malformed);
Check(Missing() && (int)CharacterStates.Get(Local, "end") == 123, "malformed optional timer cannot block normal state");
CharacterStates.InvalidateSnapshot(Local);
CharacterStates.MaybeRequestSync(Local);
Local.Instance = "two";
MultiplayerApi.Deliver();
MultiplayerBridge.Client(MultiplayerBridge.Push);
Check(Missing(), "another instance cannot inherit an earlier snapshot or push");
Local.Instance = "one";
Local.Character = "another";
MultiplayerBridge.Client(MultiplayerBridge.Push);
Check(Missing(), "another character rejects the previous character's push");
Local.Character = "test";
Push(3850);
Check(Has(100), "fresh state is available before clearing the body");
CharacterStates.Clear(Local);
Check(Missing(), "cleared identity has no display data");

Check(new CooldownDisplay(300, 2.4f, false, false).Seconds == 3, "rounded up");
Check(new CooldownDisplay(3600, 3500, false, false).Seconds == 3500, "no arbitrary cap on long cooldowns");
Check(new CooldownDisplay(300, 0, false, false).Caption(true) == "冷却完成", "ready caption");
Check(new CooldownDisplay(300, 0, false, true).Caption(false) == "Syncing", "pending built-in timer");
for (int i = 0; i < 5; i++)
{
    var estimate = new CooldownDisplay(100, 90 - 20 * i, true, false);
    Check(estimate.Seconds == 0 && estimate.Percent == 10 + 20 * i, "unchipped estimate " + i);
}
Check(new CooldownDisplay(300, 0, true, false).Percent == 90, "unchipped estimate hides exact completion");
Console.WriteLine($"PASS {checks} cooldown checks, including host/client clock skew and delayed snapshots");
