using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Crux.Models;
using Crux.Storage;

namespace Crux.Api;

/// <summary>
/// 嵌入 API 客户端。输出统一做 L2 归一化，维度不符抛 E5001，
/// 端点不可达抛 E5002；批处理按 ≤32 条、失败重试 2 次（1s/4s）、远程端点 200ms 间隔限速。
/// </summary>
public sealed class EmbeddingClient
{
    private readonly HttpClient _http;
    private readonly LogService _log;

    public EmbeddingClient(HttpClient http, LogService log)
    {
        _http = http;
        _log = log;
    }

    public const int BatchSize = 32;

    public async Task<float[][]> EmbedAsync(string apiRoot, string apiKey, string model, IReadOnlyList<string> inputs,
        int expectedDim, bool isRemote, CancellationToken ct)
    {
        var result = new List<float[]>(inputs.Count);
        for (int i = 0; i < inputs.Count; i += BatchSize)
        {
            var batch = inputs.Skip(i).Take(BatchSize).ToList();
            var vectors = await EmbedBatchWithRetryAsync(apiRoot, apiKey, model, batch, ct).ConfigureAwait(false);
            foreach (var v in vectors)
            {
                if (expectedDim > 0 && v.Length != expectedDim)
                    throw TuiError.Index($"嵌入维度 {v.Length} 与设定 {expectedDim} 不一致");
                result.Add(v);
            }
            if (isRemote && i + BatchSize < inputs.Count)
                await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return result.ToArray();
    }

    private async Task<List<float[]>> EmbedBatchWithRetryAsync(string apiRoot, string apiKey, string model, List<string> batch, CancellationToken ct)
    {
        int[] backoff = { 1000, 4000 };
        TuiError last = null;
        for (int attempt = 0; attempt <= backoff.Length; attempt++)
        {
            try
            {
                return await EmbedOnceAsync(apiRoot, apiKey, model, batch, ct).ConfigureAwait(false);
            }
            catch (TuiError te) when (te.Transient && attempt < backoff.Length && !ct.IsCancellationRequested)
            {
                last = te;
                int delay = backoff[attempt] + Random.Shared.Next(0, 250); // 抖动：并发批次不要同一毫秒再撞一次
                _log.Warn($"嵌入批次失败，{delay}ms 后重试：{te.Message}");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        throw TuiError.Embedding(last?.Message ?? "嵌入端点不可达", transient: false);
    }

    private async Task<List<float[]>> EmbedOnceAsync(string apiRoot, string apiKey, string model, List<string> batch, CancellationToken ct)
    {
        string url = (apiRoot ?? string.Empty).TrimEnd('/') + "/embeddings";
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["model"] = model,
            ["input"] = batch
        }, JsonConfig.Compact);

        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        EndpointResolver.ApplyAuth(msg, apiKey);
        msg.Content = new StringContent(body, Encoding.UTF8, "application/json");
        msg.Headers.Accept.Clear();
        msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await _http.SendAsync(msg, timeout.Token).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int status = (int)resp.StatusCode;
                // 400 之类是请求本身不合法，重试只会重复同一次错误；429/5xx 才值得再试。
                throw TuiError.Embedding($"HTTP {status} {Trim(text)}", TuiError.IsTransientStatus(status));
            }

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw TuiError.Embedding("响应缺少 data 字段", false);

            var vectors = new List<(int Index, float[] Vec)>();
            int fallbackIndex = 0;
            foreach (var item in data.EnumerateArray())
            {
                // index 可能是 null 或字符串，直接 GetInt32 会绕过 TuiError 抛原始异常
                int index = fallbackIndex;
                if (item.TryGetProperty("index", out var idx) && idx.ValueKind != JsonValueKind.Null)
                    if (!idx.TryGetInt32(out index)) index = fallbackIndex;
                if (!item.TryGetProperty("embedding", out var emb) || emb.ValueKind != JsonValueKind.Array)
                    throw TuiError.Embedding("响应缺少 embedding 字段", false);
                var vec = new float[emb.GetArrayLength()];
                int k = 0;
                foreach (var num in emb.EnumerateArray())
                {
                    // 数组元素可能是 null/字符串，TryGetSingle 失败时转成统一错误码
                    if (!num.TryGetSingle(out float value))
                        throw TuiError.Embedding("嵌入向量包含非法数值", false);
                    vec[k++] = value;
                }
                vectors.Add((index, Normalize(vec)));
                fallbackIndex++;
            }
            return vectors.OrderBy(v => v.Index).Select(v => v.Vec).ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TuiError.Embedding("嵌入请求超时");
        }
        catch (HttpRequestException ex)
        {
            throw TuiError.Embedding(ex.Message);
        }
        catch (JsonException ex)
        {
            throw TuiError.Embedding("嵌入响应解析失败：" + ex.Message, false);
        }
    }

    /// <summary>L2 归一化，零向量保持原样（相似度按 0 处理）。</summary>
    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        double norm = Math.Sqrt(sum);
        if (norm <= 1e-9) return v;
        var outv = new float[v.Length];
        for (int i = 0; i < v.Length; i++) outv[i] = (float)(v[i] / norm);
        return outv;
    }

    public static double Cosine(float[] a, float[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return 0;
        double dot = 0;
        for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    private static string Trim(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= 120 ? text : text.Substring(0, 120) + "…");
}
