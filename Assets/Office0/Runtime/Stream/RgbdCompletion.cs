#if UNITY_EDITOR_WIN
using System;
using System.Globalization;

namespace RoomXR
{
    // A terminal receipt from the preview's UI thread. FRAME is sampled and
    // must never be used as evidence that the final image was displayed.
    internal sealed class RgbdCompletion
    {
        internal readonly string Session, Outcome;
        internal readonly ulong? Frame, TimestampUs;

        RgbdCompletion(string session, string outcome, ulong? frame, ulong? timestampUs)
        {
            Session = session;
            Outcome = outcome;
            Frame = frame;
            TimestampUs = timestampUs;
        }

        internal static RgbdCompletion Parse(string line)
        {
            string session = null, outcome = null;
            ulong? frame = null, stamp = null;
            foreach (var field in line.Split(' '))
            {
                int split = field.IndexOf('=');
                if (split < 1) continue;
                string value = field.Substring(split + 1);
                switch (field.Substring(0, split))
                {
                    case "session": session = value; break;
                    case "result": outcome = value; break;
                    case "last": frame = Number(value); break;
                    case "timestampUs": stamp = Number(value); break;
                }
            }
            return new RgbdCompletion(session, outcome ?? "unknown", frame, stamp);
        }

        static ulong? Number(string value) =>
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (ulong?)null;

        internal bool Matches(string session, ulong frame, ulong timestampUs) =>
            Outcome == "drained" && !string.IsNullOrEmpty(session) && Session == session &&
            frame != ulong.MaxValue && timestampUs != ulong.MaxValue && Frame == frame && TimestampUs == timestampUs;
    }
}
#endif
