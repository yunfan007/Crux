using System.Text.RegularExpressions;
using Crux.Services;

namespace Crux.Intel;

/// <summary>
/// 分块器。按 token 分块，优先在段落/句号处断开，超出硬上限才强制切。
/// token 一律用 TokenEstimator 计算，与预算、路由共用同一把尺子。
/// </summary>
public static class Chunker
{
    private static readonly Regex SentenceSplit = new(@"(?<=[。！？；\n])|(?<=[.!?;])\s+", RegexOptions.Compiled);

    public static List<string> Split(string text, int chunkSize, int overlap)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return chunks;
        int size = Math.Clamp(chunkSize, 64, 8192);
        int ov = Math.Clamp(overlap, 0, Math.Min(256, size - 1));

        var sb = new System.Text.StringBuilder();
        int currentTokens = 0;

        foreach (var sentence in SentenceSplit.Split(text))
        {
            if (string.IsNullOrEmpty(sentence)) continue;
            int st = TokenEstimator.Estimate(sentence);

            if (currentTokens + st > size && sb.Length > 0)
            {
                string flushed = sb.ToString().Trim();
                if (flushed.Length > 0) chunks.Add(flushed);
                string tail = TailForOverlap(flushed, ov);
                sb.Clear();
                sb.Append(tail);
                currentTokens = TokenEstimator.Estimate(tail);
            }

            // 单句本身超过上限：按字符硬切
            if (st > size)
            {
                // 剩余空间可能 ≤0（overlap 已占满），至少留 1 个 token 的切分尺寸
                foreach (var piece in HardSplit(sentence, Math.Max(1, size - currentTokens)))
                {
                    if (currentTokens + TokenEstimator.Estimate(piece) > size && sb.Length > 0)
                    {
                        string flushed = sb.ToString().Trim();
                        if (flushed.Length > 0) chunks.Add(flushed);
                        string tail = TailForOverlap(flushed, ov);
                        sb.Clear();
                        sb.Append(tail);
                        currentTokens = TokenEstimator.Estimate(tail);
                    }
                    sb.Append(piece);
                    currentTokens += TokenEstimator.Estimate(piece);
                }
                continue;
            }

            sb.Append(sentence);
            currentTokens += st;
        }

        string last = sb.ToString().Trim();
        if (last.Length > 0) chunks.Add(last);
        return chunks;
    }

    /// <summary>取尾部近似 overlap 个 token 的文本，作为下一块的前缀。</summary>
    private static string TailForOverlap(string text, int overlapTokens)
    {
        if (overlapTokens <= 0 || string.IsNullOrEmpty(text)) return string.Empty;
        int take = Math.Min(text.Length, overlapTokens * 2);
        while (take > 0 && TokenEstimator.Estimate(text.Substring(text.Length - take)) > overlapTokens)
            take -= 2;
        if (take <= 0) return string.Empty;
        // 起点落在代理对的正中间时向后让一位，宁可少一个字符也不产出孤立代理项
        int start = text.Length - take;
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]) && char.IsHighSurrogate(text[start - 1]))
        {
            start++;
            take--;
        }
        if (take <= 0) return string.Empty;
        string tail = text.Substring(start, take);
        int cut = tail.IndexOfAny(new[] { '。', '！', '？', '\n', '.', '!', '?' });
        return cut >= 0 && cut + 1 < tail.Length ? tail.Substring(cut + 1) : tail;
    }

    private static IEnumerable<string> HardSplit(string sentence, int size)
    {
        int cursor = 0;
        while (cursor < sentence.Length)
        {
            int take = Math.Min(size * 2, sentence.Length - cursor);
            // 逐步收缩，保证每片估算不超过 size
            while (take > 1 && TokenEstimator.Estimate(sentence.Substring(cursor, take)) > size) take -= 2;
            // 切口落在代理对中间时调整边界：能退就退一位；极窄预算（take=1）宁可多带走半个码位也不拆开 emoji
            int cut = cursor + take;
            if (cut < sentence.Length && cut > cursor
                && char.IsHighSurrogate(sentence[cut - 1]) && char.IsLowSurrogate(sentence[cut]))
            {
                if (take > 1) take--;
                else take++;
            }
            if (take <= 0) take = 1;
            yield return sentence.Substring(cursor, take);
            cursor += take;
        }
    }
}
