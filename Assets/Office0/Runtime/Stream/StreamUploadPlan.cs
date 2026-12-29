#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;

namespace RoomXR
{
    // One history per physical GPU buffer. During double buffering the back
    // buffer may be several revisions behind. Only skip an identical block
    // whose byte offset *in this buffer* is unchanged.
    internal sealed class StreamUploadPlan
    {
        readonly Dictionary<uint, GaussianRange> layout = new Dictionary<uint, GaussianRange>();
        readonly List<(int first, int end)> spans = new List<(int, int)>();
        string session;
        int cursor;

        public int Changed { get; private set; }
        public bool Done => cursor >= spans.Count;

        public void Invalidate()
        {
            layout.Clear();
            session = null;
        }

        public void Prepare(GaussianFrame frame)
        {
            Changed = cursor = 0;
            spans.Clear();
            for (int i = 0; i < frame.BlockCount; ++i)
            {
                var block = frame.Ranges[i];
                if (frame.Session == session && layout.TryGetValue(block.Id, out var old) &&
                    old.Start == block.Start && old.Count == block.Count && old.Revision == block.Revision) continue;
                int first = block.Start, end = block.Start + block.Count;
                Changed += block.Count;
                if (spans.Count != 0 && spans[spans.Count - 1].end == first)
                    spans[spans.Count - 1] = (spans[spans.Count - 1].first, end);
                else spans.Add((first, end));
            }
            // Aborted uploads must invalidate the entire history of this buffer.
            Invalidate();
        }

        public (int start, int count) Next(int budget)
        {
            var span = spans[cursor];
            int n = Math.Min(budget, span.end - span.first);
            if (span.first + n == span.end) cursor++;
            else spans[cursor] = (span.first + n, span.end);
            return (span.first, n);
        }

        public void Commit(GaussianFrame frame)
        {
            if (!Done) throw new InvalidOperationException("GPU 上传未完成");
            session = frame.Session;
            for (int i = 0; i < frame.BlockCount; ++i)
                layout.Add(frame.Ranges[i].Id, frame.Ranges[i]);
        }
    }
}
#endif
