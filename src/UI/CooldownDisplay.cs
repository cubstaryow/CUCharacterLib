using System;

namespace CUCharacterLib
{
    // Display only. The top estimate also covers the final fifth, so it cannot reveal the ready frame.
    internal readonly struct CooldownDisplay
    {
        internal readonly int Percent, Seconds;
        internal readonly bool Approximate, Pending;

        internal CooldownDisplay(float duration, float remaining, bool approximate, bool pending)
        {
            Approximate = approximate;
            Pending = !approximate && pending;
            float fraction = Math.Max(0, Math.Min(1, 1 - remaining / duration));
            Percent = approximate ? 10 + 20 * Math.Min(4, (int)(fraction * 5))
                : pending || remaining > 0 ? Math.Min(99, (int)(fraction * 100)) : 100;
            Seconds = approximate || pending ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(Math.Max(0d, remaining)));
        }

        internal string Caption(bool zh)
        {
            if (Approximate) return (zh ? "估算 " : "Est. ") + Percent + "%";
            if (Pending) return zh ? "确认中" : "Syncing";
            if (Seconds == 0) return zh ? "冷却完成" : "Ready";
            return Seconds + (zh ? " 秒" : " s");
        }
    }
}
